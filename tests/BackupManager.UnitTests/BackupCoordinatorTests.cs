using System.IO.Compression;
using BackupManager.Application;
using BackupManager.Domain;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BackupManager.UnitTests;

public class BackupCoordinatorTests
{
    [Fact]
    public async Task RunAsync_Success_FinalizesFileAndRecordsHistory()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = await ctx.AddProfileAsync(ctx.NewProfile());
        var coordinator = ctx.CreateCoordinator();
        var phases = new List<BackupPhase>();
        coordinator.ProgressChanged += (_, p) => phases.Add(p.Phase);

        var run = await coordinator.RunAsync(profile.Id, TriggerType.Manual);

        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.NotNull(run.OutputPath);
        Assert.True(File.Exists(run.OutputPath));
        Assert.Equal("-- dump data\n", await File.ReadAllTextAsync(run.OutputPath!));
        Assert.Equal(run.OutputBytes, new FileInfo(run.OutputPath!).Length);
        Assert.Null(run.ErrorCode);
        Assert.Null(run.SafeErrorMessage);
        Assert.NotNull(run.StartedAtUtc);
        Assert.NotNull(run.FinishedAtUtc);
        Assert.NotNull(run.DurationMs);
        Assert.Equal("MySQL", ctx.Tools.Info.Flavor);
        Assert.Equal("8.4.13", run.ToolVersion);
        Assert.Equal(["users", "orders"], System.Text.Json.JsonSerializer.Deserialize<List<string>>(run.TablesSnapshotJson));
        Assert.Empty(Directory.GetFiles(ctx.OutputDir, "*.dbup.partial"));
        Assert.Contains(BackupPhase.Running, phases);
        Assert.Contains(BackupPhase.Completed, phases);

        var stored = await ctx.RunRepository.GetByIdAsync(run.Id, CancellationToken.None);
        Assert.Equal(RunStatus.Succeeded, stored!.Status);
        var updatedProfile = await ctx.ProfileRepository.GetByIdAsync(profile.Id, CancellationToken.None);
        Assert.NotNull(updatedProfile!.LastRunAtUtc);
        Assert.Equal(0, coordinator.ActiveCount);
        Assert.False(coordinator.HasActiveRuns);
    }

    [Fact]
    public async Task RunAsync_RunnerReceivesSelectedTablesOnly()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = ctx.NewProfile("Subset", tables: ["orders"]);
        profile.FileNamePattern = "{profile}_{timestamp}_{id}.sql";
        await ctx.AddProfileAsync(profile);
        var coordinator = ctx.CreateCoordinator();

        var run = await coordinator.RunAsync(profile.Id, TriggerType.Manual);

        Assert.Equal(RunStatus.Succeeded, run.Status);
        var request = Assert.Single(ctx.Runner.Requests);
        Assert.Equal(["orders"], request.Tables);
        Assert.Equal("s3cret!", request.Password);
        Assert.Equal(profile.OutputDirectory, Path.GetDirectoryName(request.PartialOutputPath));
        Assert.EndsWith(".sql.dbup.partial", request.PartialOutputPath);
        Assert.StartsWith("Subset_", Path.GetFileName(run.OutputPath));
    }

    [Fact]
    public async Task RunAsync_PasswordlessProfile_UsesEmptyPasswordAndSkipsSecretStore()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = ctx.NewProfile("Tanpa Password");
        profile.HasPassword = false;
        await ctx.AddProfileAsync(profile, password: null);
        ctx.Secrets.Available = false; // profil tanpa password tidak boleh membutuhkan secret store
        var coordinator = ctx.CreateCoordinator();

        var run = await coordinator.RunAsync(profile.Id, TriggerType.Manual);

        Assert.Equal(RunStatus.Succeeded, run.Status);
        var request = Assert.Single(ctx.Runner.Requests);
        Assert.Equal(string.Empty, request.Password);
    }

    [Fact]
    public async Task RunAsync_NonZeroExit_DeletesPartialAndRecordsSafeFailure()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = await ctx.AddProfileAsync(ctx.NewProfile());
        ctx.Runner.Handler = (request, _) =>
        {
            File.WriteAllText(request.PartialOutputPath, "partial data");
            return Task.FromResult(new DumpProcessResult(2, false, false, 25));
        };
        var coordinator = ctx.CreateCoordinator();

        var run = await coordinator.RunAsync(profile.Id, TriggerType.Manual);

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal(ErrorCodes.DumpFailed, run.ErrorCode);
        Assert.Contains("kode keluar 2", run.SafeErrorMessage);
        Assert.Null(run.OutputPath);
        Assert.Equal(0, run.OutputBytes);
        Assert.Empty(Directory.GetFiles(ctx.OutputDir));
        var stored = await ctx.RunRepository.GetByIdAsync(run.Id, CancellationToken.None);
        Assert.Equal(RunStatus.Failed, stored!.Status);
        Assert.Equal(ErrorCodes.DumpFailed, stored.ErrorCode);
    }

    [Fact]
    public async Task RunAsync_DependencyMissing_MapsToSpecificErrorCode()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = await ctx.AddProfileAsync(ctx.NewProfile());
        ctx.Runner.Handler = (_, _) => Task.FromResult(new DumpProcessResult(-1073741515, false, true, 5));
        var coordinator = ctx.CreateCoordinator();

        var run = await coordinator.RunAsync(profile.Id, TriggerType.Manual);

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal(ErrorCodes.ToolDependencyMissing, run.ErrorCode);
        Assert.Contains("Visual C++", run.SafeErrorMessage);
    }

    [Fact]
    public async Task RunAsync_EmptyOutput_RecordsFailed()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = await ctx.AddProfileAsync(ctx.NewProfile());
        ctx.Runner.Handler = (_, _) => Task.FromResult(new DumpProcessResult(0, false, false, 5));
        var coordinator = ctx.CreateCoordinator();

        var run = await coordinator.RunAsync(profile.Id, TriggerType.Manual);

        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal(ErrorCodes.DumpEmptyOutput, run.ErrorCode);
        Assert.Empty(Directory.GetFiles(ctx.OutputDir));
    }

    [Fact]
    public async Task RunAsync_Cancel_StopsProcessAndRemovesPartial()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = await ctx.AddProfileAsync(ctx.NewProfile());
        var coordinator = ctx.CreateCoordinator();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        ctx.Runner.Handler = async (request, ct) =>
        {
            await File.WriteAllTextAsync(request.PartialOutputPath, "partial");
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
            }

            return new DumpProcessResult(-1, true, false, 20);
        };

        var running = coordinator.RunAsync(profile.Id, TriggerType.Manual);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var active = Assert.Single(coordinator.GetActive());
        await coordinator.CancelAsync(active.RunId);
        var run = await running.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(RunStatus.Cancelled, run.Status);
        Assert.Equal(ErrorCodes.Cancelled, run.ErrorCode);
        Assert.Null(run.OutputPath);
        Assert.Empty(Directory.GetFiles(ctx.OutputDir));
        Assert.False(coordinator.HasActiveRuns);
    }

    [Fact]
    public async Task RunAsync_SameProfileConcurrent_IsRejected()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = await ctx.AddProfileAsync(ctx.NewProfile());
        var coordinator = ctx.CreateCoordinator();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        ctx.Runner.Handler = async (request, _) =>
        {
            await File.WriteAllTextAsync(request.PartialOutputPath, "data");
            started.TrySetResult();
            await release.Task;
            return new DumpProcessResult(0, false, false, 10);
        };

        var first = coordinator.RunAsync(profile.Id, TriggerType.Manual);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var ex = await Assert.ThrowsAsync<BackupOperationException>(() => coordinator.RunAsync(profile.Id, TriggerType.Scheduled));
        Assert.Equal(ErrorCodes.BackupAlreadyRunning, ex.ErrorCode);

        release.SetResult();
        var firstRun = await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunStatus.Succeeded, firstRun.Status);
        Assert.Single(ctx.Runner.Requests);
        Assert.Equal(1, await ctx.RunRepository.CountAsync(profile.Id, CancellationToken.None));
    }

    [Fact]
    public async Task RunAsync_GlobalParallelismLimit_IsEnforced()
    {
        await using var ctx = await TestContext.CreateAsync();
        ctx.Settings.Value.GlobalParallelism = 1;
        var profileA = await ctx.AddProfileAsync(ctx.NewProfile("A"));
        var profileB = await ctx.AddProfileAsync(ctx.NewProfile("B"));
        var coordinator = ctx.CreateCoordinator();
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        ctx.Runner.Handler = async (request, _) =>
        {
            if (request.DatabaseName == "billing" && request.Tables.Count == 2 && !aStarted.Task.IsCompleted)
            {
                await File.WriteAllTextAsync(request.PartialOutputPath, "A");
                aStarted.TrySetResult();
                await releaseA.Task;
                return new DumpProcessResult(0, false, false, 10);
            }

            await File.WriteAllTextAsync(request.PartialOutputPath, "B");
            return new DumpProcessResult(0, false, false, 10);
        };

        var runA = coordinator.RunAsync(profileA.Id, TriggerType.Manual);
        await aStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var runB = coordinator.RunAsync(profileB.Id, TriggerType.Manual);
        await Task.Delay(300);

        Assert.False(runB.IsCompleted);
        Assert.Equal(2, coordinator.ActiveCount);
        Assert.Contains(coordinator.GetActive(), a => a.ProfileId == profileB.Id && a.Phase == BackupPhase.WaitingForSlot);
        Assert.Equal(1, ctx.Runner.MaxConcurrent);

        releaseA.SetResult();
        var results = await Task.WhenAll(runA, runB).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(results, r => Assert.Equal(RunStatus.Succeeded, r.Status));
        Assert.Equal(1, ctx.Runner.MaxConcurrent);
    }

    [Fact]
    public async Task RunAsync_ValidationFailures_DoNotCreateRuns()
    {
        await using var ctx = await TestContext.CreateAsync();
        var coordinator = ctx.CreateCoordinator();

        var disabled = await ctx.AddProfileAsync(ctx.NewProfile("Disabled", enabled: false));
        var exDisabled = await Assert.ThrowsAsync<BackupOperationException>(() => coordinator.RunAsync(disabled.Id, TriggerType.Manual));
        Assert.Equal(ErrorCodes.ProfileDisabled, exDisabled.ErrorCode);

        var noTables = ctx.NewProfile("NoTables");
        noTables.SelectedTables.Clear();
        await ctx.AddProfileAsync(noTables);
        var exTables = await Assert.ThrowsAsync<BackupOperationException>(() => coordinator.RunAsync(noTables.Id, TriggerType.Manual));
        Assert.Equal(ErrorCodes.NoTablesSelected, exTables.ErrorCode);

        var noSecret = await ctx.AddProfileAsync(ctx.NewProfile("NoSecret"), password: null);
        var exSecret = await Assert.ThrowsAsync<BackupOperationException>(() => coordinator.RunAsync(noSecret.Id, TriggerType.Manual));
        Assert.Equal(ErrorCodes.SecretMissing, exSecret.ErrorCode);

        var missingTable = await ctx.AddProfileAsync(ctx.NewProfile("MissingTable", tables: ["users", "ghost_table"]));
        var exTable = await Assert.ThrowsAsync<BackupOperationException>(() => coordinator.RunAsync(missingTable.Id, TriggerType.Manual));
        Assert.Equal(ErrorCodes.TableUnavailable, exTable.ErrorCode);
        Assert.Contains("ghost_table", exTable.SafeMessage);

        ctx.Tools.Info = new DumpToolInfo(false, null, null, "Unknown", ErrorCodes.ToolNotFound, "mysqldump tidak ditemukan.");
        var toolFail = await ctx.AddProfileAsync(ctx.NewProfile("NoTool"));
        var exTool = await Assert.ThrowsAsync<BackupOperationException>(() => coordinator.RunAsync(toolFail.Id, TriggerType.Manual));
        Assert.Equal(ErrorCodes.ToolNotFound, exTool.ErrorCode);

        Assert.Empty(await ctx.RunRepository.GetActiveRunsAsync(CancellationToken.None));
        foreach (var p in await ctx.ProfileRepository.GetAllAsync(CancellationToken.None))
        {
            Assert.Equal(0, await ctx.RunRepository.CountAsync(p.Id, CancellationToken.None));
        }

        Assert.False(coordinator.HasActiveRuns);
        Assert.Empty(ctx.Runner.Requests);
    }

    [Fact]
    public async Task RunAsync_DatabaseUnreachable_MapsError()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = await ctx.AddProfileAsync(ctx.NewProfile());
        ctx.Metadata.FailureMessage = "Tidak dapat terhubung ke server database.";
        var coordinator = ctx.CreateCoordinator();

        var ex = await Assert.ThrowsAsync<BackupOperationException>(() => coordinator.RunAsync(profile.Id, TriggerType.Manual));
        Assert.Equal(ErrorCodes.DatabaseUnreachable, ex.ErrorCode);
        Assert.Equal(0, await ctx.RunRepository.CountAsync(profile.Id, CancellationToken.None));
    }

    [Fact]
    public async Task RunAsync_FinalNameCollision_GeneratesNewName()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = ctx.NewProfile("Collision");
        profile.FileNamePattern = "{profile}.sql";
        await ctx.AddProfileAsync(profile);
        var existingPath = Path.Combine(ctx.OutputDir, "Collision.sql");
        await File.WriteAllTextAsync(existingPath, "existing");
        var coordinator = ctx.CreateCoordinator();

        var run = await coordinator.RunAsync(profile.Id, TriggerType.Manual);

        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal(Path.Combine(ctx.OutputDir, "Collision-2.sql"), run.OutputPath);
        Assert.Equal("existing", await File.ReadAllTextAsync(existingPath));
        Assert.Equal("-- dump data\n", await File.ReadAllTextAsync(run.OutputPath!));
    }

    [Fact]
    public async Task RunAsync_CompressOutput_CreatesGzipWithSameContent()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = ctx.NewProfile("Compressed");
        profile.CompressOutput = true;
        await ctx.AddProfileAsync(profile);
        const string content = "-- dump data\nCREATE TABLE users (id INT);\n";
        ctx.Runner.Handler = (request, _) =>
        {
            File.WriteAllText(request.PartialOutputPath, content);
            return Task.FromResult(new DumpProcessResult(0, false, false, 10));
        };
        var coordinator = ctx.CreateCoordinator();

        var run = await coordinator.RunAsync(profile.Id, TriggerType.Manual);

        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.NotNull(run.OutputPath);
        Assert.EndsWith(".sql.gz", run.OutputPath);
        Assert.True(File.Exists(run.OutputPath));
        Assert.Equal(new FileInfo(run.OutputPath!).Length, run.OutputBytes);
        await using (var file = File.OpenRead(run.OutputPath!))
        await using (var gzip = new GZipStream(file, CompressionMode.Decompress))
        using (var reader = new StreamReader(gzip))
        {
            Assert.Equal(content, await reader.ReadToEndAsync());
        }

        Assert.Empty(Directory.GetFiles(ctx.OutputDir, "*.dbup.partial*"));
        Assert.Single(Directory.GetFiles(ctx.OutputDir));
    }

    [Fact]
    public async Task RunAsync_CompressOutput_FinalNameCollision_GeneratesNewGzipName()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = ctx.NewProfile("CompressedCollision");
        profile.FileNamePattern = "{profile}.sql";
        profile.CompressOutput = true;
        await ctx.AddProfileAsync(profile);
        var existingPath = Path.Combine(ctx.OutputDir, "CompressedCollision.sql.gz");
        await File.WriteAllTextAsync(existingPath, "existing");
        var coordinator = ctx.CreateCoordinator();

        var run = await coordinator.RunAsync(profile.Id, TriggerType.Manual);

        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal(Path.Combine(ctx.OutputDir, "CompressedCollision-2.sql.gz"), run.OutputPath);
        Assert.Equal("existing", await File.ReadAllTextAsync(existingPath));
        await using var file = File.OpenRead(run.OutputPath!);
        await using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip);
        Assert.Equal("-- dump data\n", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task RunAsync_CreatesMissingOutputDirectory()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = ctx.NewProfile("NewDir");
        profile.OutputDirectory = Path.Combine(ctx.Root, "nested", "backup");
        await ctx.AddProfileAsync(profile);
        var coordinator = ctx.CreateCoordinator();

        var run = await coordinator.RunAsync(profile.Id, TriggerType.Manual);

        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.True(File.Exists(run.OutputPath));
        Assert.StartsWith(profile.OutputDirectory, run.OutputPath);
    }
}
