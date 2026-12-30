using BackupManager.Application;
using BackupManager.Domain;
using BackupManager.Infrastructure;
using BackupManager.Infrastructure.Dumps;
using BackupManager.Infrastructure.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Quartz;
using Xunit;

namespace BackupManager.UnitTests;

internal sealed class FakeScheduler : IBackupScheduler
{
    public bool IsStarted { get; set; } = true;
    public int ScheduledJobCount { get; private set; }
    public List<Guid> Rescheduled { get; } = new();
    public List<Guid> Removed { get; } = new();
    public DateTimeOffset? NextRun { get; set; }

    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    public Task RescheduleAsync(BackupProfile profile, CancellationToken ct)
    {
        Rescheduled.Add(profile.Id);
        ScheduledJobCount = profile.IsEnabled && profile.ScheduleEnabled ? 1 : 0;
        return Task.CompletedTask;
    }

    public Task RemoveAsync(Guid profileId, CancellationToken ct)
    {
        Removed.Add(profileId);
        ScheduledJobCount = 0;
        return Task.CompletedTask;
    }

    public Task<DateTimeOffset?> GetNextRunAsync(Guid profileId, CancellationToken ct) => Task.FromResult(NextRun);
}

public class ProfileServicePasswordOptionalTests
{
    private static ProfileDraft NewDraft(string name, string outputDir, string? password)
        => new()
        {
            Name = name,
            Host = "db.local",
            Port = 3306,
            DatabaseName = "billing",
            Username = "backup",
            NewPassword = password,
            OutputDirectory = outputDir,
            FileNamePattern = "{profile}_{timestamp}_{id}.sql",
            SelectedTables = ["users"],
            IsEnabled = true,
            ScheduleEnabled = false,
            TimeZoneId = "UTC"
        };

    [Fact]
    public async Task SaveAsync_NewProfileWithoutPassword_SucceedsWithoutTouchingSecretStore()
    {
        await using var ctx = await TestContext.CreateAsync();
        ctx.Secrets.Available = false;
        var scheduler = new FakeScheduler();
        var service = new ProfileService(ctx.ProfileRepository, ctx.Secrets, scheduler, NullLogger<ProfileService>.Instance, ctx.Time);

        var saved = await service.SaveAsync(NewDraft("Tanpa Password", ctx.OutputDir, password: null), CancellationToken.None);

        Assert.False(saved.HasPassword);
        Assert.Empty(ctx.Secrets.Secrets);
        Assert.Contains(saved.Id, scheduler.Rescheduled);
        var stored = await ctx.ProfileRepository.GetByIdAsync(saved.Id, CancellationToken.None);
        Assert.NotNull(stored);
        Assert.False(stored!.HasPassword);
    }

    [Fact]
    public async Task SaveAsync_NewProfileWithPassword_StoresSecretAndSetsFlag()
    {
        await using var ctx = await TestContext.CreateAsync();
        var service = new ProfileService(ctx.ProfileRepository, ctx.Secrets, new FakeScheduler(), NullLogger<ProfileService>.Instance, ctx.Time);

        var saved = await service.SaveAsync(NewDraft("Dengan Password", ctx.OutputDir, "rahasia"), CancellationToken.None);

        Assert.True(saved.HasPassword);
        Assert.Equal("rahasia", ctx.Secrets.Secrets[saved.SecretRef]);
    }

    [Fact]
    public async Task SaveAsync_RemoveStoredPassword_DeletesSecretAndClearsFlag()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = await ctx.AddProfileAsync(ctx.NewProfile("Hapus Password"), password: "lama");
        var service = new ProfileService(ctx.ProfileRepository, ctx.Secrets, new FakeScheduler(), NullLogger<ProfileService>.Instance, ctx.Time);
        var draft = ProfileDraft.FromProfile(profile);
        draft.RemoveStoredPassword = true;
        draft.NewPassword = "diabaikan";

        var saved = await service.SaveAsync(draft, CancellationToken.None);

        Assert.False(saved.HasPassword);
        Assert.DoesNotContain(profile.SecretRef, ctx.Secrets.Secrets.Keys);
        var stored = await ctx.ProfileRepository.GetByIdAsync(profile.Id, CancellationToken.None);
        Assert.False(stored!.HasPassword);
    }

    [Fact]
    public async Task SaveAsync_AddPasswordToPasswordlessProfile_StoresSecretAndSetsFlag()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = ctx.NewProfile("Tambah Password");
        profile.HasPassword = false;
        await ctx.AddProfileAsync(profile, password: null);
        var service = new ProfileService(ctx.ProfileRepository, ctx.Secrets, new FakeScheduler(), NullLogger<ProfileService>.Instance, ctx.Time);
        var draft = ProfileDraft.FromProfile(profile);
        draft.NewPassword = "baru";

        var saved = await service.SaveAsync(draft, CancellationToken.None);

        Assert.True(saved.HasPassword);
        Assert.Equal("baru", ctx.Secrets.Secrets[profile.SecretRef]);
    }

    [Fact]
    public async Task SaveAsync_EditPasswordlessProfileWithBlankPassword_StaysPasswordless()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = ctx.NewProfile("Tetap Tanpa Password");
        profile.HasPassword = false;
        await ctx.AddProfileAsync(profile, password: null);
        var service = new ProfileService(ctx.ProfileRepository, ctx.Secrets, new FakeScheduler(), NullLogger<ProfileService>.Instance, ctx.Time);
        var draft = ProfileDraft.FromProfile(profile);
        draft.Name = "Tetap Tanpa Password (Edit)";
        ctx.Secrets.Available = false; // tidak boleh menyentuh secret store sama sekali

        var saved = await service.SaveAsync(draft, CancellationToken.None);

        Assert.False(saved.HasPassword);
        Assert.Equal("Tetap Tanpa Password (Edit)", saved.Name);
        Assert.Empty(ctx.Secrets.Secrets);
    }

    [Fact]
    public async Task SaveAsync_PasswordProfileWithMissingSecret_StillFailsValidation()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = await ctx.AddProfileAsync(ctx.NewProfile("Secret Hilang"), password: null);
        var service = new ProfileService(ctx.ProfileRepository, ctx.Secrets, new FakeScheduler(), NullLogger<ProfileService>.Instance, ctx.Time);
        var draft = ProfileDraft.FromProfile(profile);

        var ex = await Assert.ThrowsAsync<ProfileValidationException>(() => service.SaveAsync(draft, CancellationToken.None));
        Assert.Contains(ex.Errors, e => e.Contains("Password tersimpan", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SaveAsync_RemovePasswordWhenSecretStoreUnavailable_ReturnsActionableError()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = await ctx.AddProfileAsync(ctx.NewProfile("Gagal Hapus"), password: "lama");
        var service = new ProfileService(ctx.ProfileRepository, ctx.Secrets, new FakeScheduler(), NullLogger<ProfileService>.Instance, ctx.Time);
        var draft = ProfileDraft.FromProfile(profile);
        draft.RemoveStoredPassword = true;
        ctx.Secrets.Available = false;

        var ex = await Assert.ThrowsAsync<ProfileValidationException>(() => service.SaveAsync(draft, CancellationToken.None));
        Assert.Contains(ex.Errors, e => e.Contains("Secret store", StringComparison.OrdinalIgnoreCase));
        var stored = await ctx.ProfileRepository.GetByIdAsync(profile.Id, CancellationToken.None);
        Assert.True(stored!.HasPassword);
        Assert.Equal("lama", ctx.Secrets.Secrets[profile.SecretRef]);
    }

    [Fact]
    public async Task ConnectionService_NewProfileWithoutPassword_UsesEmptyPassword()
    {
        await using var ctx = await TestContext.CreateAsync();
        var service = new ConnectionService(ctx.Metadata, ctx.Secrets, ctx.Settings, NullLogger<ConnectionService>.Instance);
        var draft = new ProfileDraft { Host = "db", Port = 3306, DatabaseName = "billing", Username = "backup", NewPassword = null };

        var test = await service.TestConnectionAsync(draft, CancellationToken.None);

        Assert.True(test.Success);
        Assert.Equal(string.Empty, ctx.Metadata.Requests[^1].Password);
        var tables = await service.LoadTablesAsync(draft, CancellationToken.None);
        Assert.True(tables.Success);
        Assert.Equal(string.Empty, ctx.Metadata.Requests[^1].Password);
    }

    [Fact]
    public async Task ConnectionService_PasswordlessProfileAndRemovePasswordDraft_UseEmptyPassword()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = ctx.NewProfile("Tanpa Password");
        profile.HasPassword = false;
        await ctx.AddProfileAsync(profile, password: null);
        var service = new ConnectionService(ctx.Metadata, ctx.Secrets, ctx.Settings, NullLogger<ConnectionService>.Instance);

        var passwordlessDraft = ProfileDraft.FromProfile(profile);
        var result = await service.TestConnectionAsync(passwordlessDraft, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal(string.Empty, ctx.Metadata.Requests[^1].Password);

        var withPassword = await ctx.AddProfileAsync(ctx.NewProfile("Dengan Password"), password: "stored-pw");
        var removeDraft = ProfileDraft.FromProfile(withPassword);
        removeDraft.RemoveStoredPassword = true;
        var removeResult = await service.TestConnectionAsync(removeDraft, CancellationToken.None);
        Assert.True(removeResult.Success);
        Assert.Equal(string.Empty, ctx.Metadata.Requests[^1].Password);
    }
}

public class ProfileAndConnectionServiceTests
{
    [Fact]
    public async Task SaveAsync_NewProfile_StoresSecretAndSchedules()
    {
        await using var ctx = await TestContext.CreateAsync();
        var scheduler = new FakeScheduler();
        var service = new ProfileService(ctx.ProfileRepository, ctx.Secrets, scheduler, NullLogger<ProfileService>.Instance, ctx.Time);

        var draft = new ProfileDraft
        {
            Name = "  Billing Harian ",
            Host = "db.local",
            Port = 3306,
            DatabaseName = "billing",
            Username = "backup",
            NewPassword = "rahasia",
            OutputDirectory = ctx.OutputDir,
            FileNamePattern = "{profile}_{timestamp}_{id}.sql",
            SelectedTables = ["users", "users", "orders"],
            IsEnabled = true,
            ScheduleEnabled = false,
            TimeZoneId = "UTC"
        };

        var saved = await service.SaveAsync(draft, CancellationToken.None);

        Assert.Equal("Billing Harian", saved.Name);
        Assert.Equal(["users", "orders"], saved.SelectedTables);
        Assert.Equal($"dbackup-profile-{saved.Id:N}", saved.SecretRef);
        Assert.Equal("rahasia", ctx.Secrets.Secrets[saved.SecretRef]);
        Assert.Contains(saved.Id, scheduler.Rescheduled);
        Assert.Single(await ctx.ProfileRepository.GetAllAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SaveAsync_DuplicateNameCaseInsensitive_ThrowsValidation()
    {
        await using var ctx = await TestContext.CreateAsync();
        await ctx.AddProfileAsync(ctx.NewProfile("Billing"));
        var service = new ProfileService(ctx.ProfileRepository, ctx.Secrets, new FakeScheduler(), NullLogger<ProfileService>.Instance, ctx.Time);
        var draft = ProfileDraft.FromProfile(ctx.NewProfile("BILLING"));
        draft.Id = null;
        draft.NewPassword = "pw";

        var ex = await Assert.ThrowsAsync<ProfileValidationException>(() => service.SaveAsync(draft, CancellationToken.None));
        Assert.Contains(ex.Errors, e => e.Contains("sudah digunakan", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SaveAsync_EditWithBlankPassword_KeepsStoredSecret()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = await ctx.AddProfileAsync(ctx.NewProfile("Edit Me"), password: "lama");
        var service = new ProfileService(ctx.ProfileRepository, ctx.Secrets, new FakeScheduler(), NullLogger<ProfileService>.Instance, ctx.Time);
        var draft = ProfileDraft.FromProfile(profile);
        draft.Name = "Edit Baru";
        draft.NewPassword = null;
        draft.SelectedTables = ["orders"];

        var saved = await service.SaveAsync(draft, CancellationToken.None);

        Assert.Equal("Edit Baru", saved.Name);
        Assert.Equal("lama", ctx.Secrets.Secrets[profile.SecretRef]);
        Assert.Equal(profile.SecretRef, saved.SecretRef);
        Assert.Equal(profile.CreatedAtUtc, saved.CreatedAtUtc);
    }

    [Fact]
    public async Task SaveAsync_SecretStoreUnavailable_ThrowsActionableMessage()
    {
        await using var ctx = await TestContext.CreateAsync();
        ctx.Secrets.Available = false;
        var service = new ProfileService(ctx.ProfileRepository, ctx.Secrets, new FakeScheduler(), NullLogger<ProfileService>.Instance, ctx.Time);
        var profile = ctx.NewProfile("No Store");
        var draft = ProfileDraft.FromProfile(profile);
        draft.Id = null;
        draft.NewPassword = "pw";

        var ex = await Assert.ThrowsAsync<ProfileValidationException>(() => service.SaveAsync(draft, CancellationToken.None));
        Assert.Contains(ex.Errors, e => e.Contains("Secret store", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DeleteAsync_RemovesProfileSecretAndSchedule()
    {
        await using var ctx = await TestContext.CreateAsync();
        var scheduler = new FakeScheduler();
        var profile = await ctx.AddProfileAsync(ctx.NewProfile("Hapus"));
        var service = new ProfileService(ctx.ProfileRepository, ctx.Secrets, scheduler, NullLogger<ProfileService>.Instance, ctx.Time);

        await service.DeleteAsync(profile.Id, CancellationToken.None);

        Assert.Empty(await ctx.ProfileRepository.GetAllAsync(CancellationToken.None));
        Assert.DoesNotContain(profile.SecretRef, ctx.Secrets.Secrets.Keys);
        Assert.Contains(profile.Id, scheduler.Removed);
    }

    [Fact]
    public async Task ConnectionService_TestAndLoadTables_UseTypedOrStoredPassword()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = await ctx.AddProfileAsync(ctx.NewProfile("Conn"), password: "stored-pw");
        var service = new ConnectionService(ctx.Metadata, ctx.Secrets, ctx.Settings, NullLogger<ConnectionService>.Instance);

        var newDraft = new ProfileDraft { Host = "db", Port = 3306, DatabaseName = "billing", Username = "backup", NewPassword = "typed" };
        var test = await service.TestConnectionAsync(newDraft, CancellationToken.None);
        Assert.True(test.Success);
        Assert.Equal("MySQL", test.Flavor);

        var tables = await service.LoadTablesAsync(newDraft, CancellationToken.None);
        Assert.True(tables.Success);
        Assert.Equal(["users", "orders", "invoices"], tables.Tables);

        var editDraft = ProfileDraft.FromProfile(profile);
        var storedResult = await service.TestConnectionAsync(editDraft, CancellationToken.None);
        Assert.True(storedResult.Success);

        ctx.Metadata.FailureMessage = "Akses ditolak oleh server database. Periksa username dan password.";
        var failed = await service.TestConnectionAsync(newDraft, CancellationToken.None);
        Assert.False(failed.Success);
        Assert.Contains("Akses ditolak", failed.Message);

        ctx.Metadata.FailureMessage = null;
        var noPassword = new ProfileDraft { Host = "db", DatabaseName = "billing", Username = "backup" };
        var emptyPasswordResult = await service.TestConnectionAsync(noPassword, CancellationToken.None);
        Assert.True(emptyPasswordResult.Success);
        Assert.Equal(string.Empty, ctx.Metadata.Requests[^1].Password);
    }
}

public class RecoveryServiceTests
{
    [Fact]
    public async Task RecoverAsync_MarksInterruptedRunsFailed_AndCleansOnlyOwnedOldPartials()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profileA = await ctx.AddProfileAsync(ctx.NewProfile("A"));
        var profileB = await ctx.AddProfileAsync(ctx.NewProfile("B"));

        var runningPartial = Path.Combine(ctx.OutputDir, "running.sql.dbup.partial");
        var queuedPartial = Path.Combine(ctx.OutputDir, "queued.sql.dbup.partial");
        await File.WriteAllTextAsync(runningPartial, "partial");
        await File.WriteAllTextAsync(queuedPartial, "partial");

        var running = new BackupRun
        {
            Id = Guid.NewGuid(), ProfileId = profileA.Id, TriggerType = TriggerType.Manual, Status = RunStatus.Running,
            CreatedAtUtc = ctx.Time.UtcNow.UtcDateTime.AddMinutes(-5), StartedAtUtc = ctx.Time.UtcNow.UtcDateTime.AddMinutes(-5),
            PartialPath = runningPartial, OutputPath = Path.Combine(ctx.OutputDir, "running.sql")
        };
        var queued = new BackupRun
        {
            Id = Guid.NewGuid(), ProfileId = profileB.Id, TriggerType = TriggerType.Scheduled, Status = RunStatus.Queued,
            CreatedAtUtc = ctx.Time.UtcNow.UtcDateTime.AddMinutes(-1), PartialPath = queuedPartial
        };
        await ctx.RunRepository.AddAsync(running, CancellationToken.None);
        await ctx.RunRepository.AddAsync(queued, CancellationToken.None);

        var oldOrphan = Path.Combine(ctx.OutputDir, "old.sql.dbup.partial");
        var recentOrphan = Path.Combine(ctx.OutputDir, "recent.sql.dbup.partial");
        var unrelated = Path.Combine(ctx.OutputDir, "unrelated.txt");
        await File.WriteAllTextAsync(oldOrphan, "old");
        await File.WriteAllTextAsync(recentOrphan, "recent");
        await File.WriteAllTextAsync(unrelated, "keep");
        File.SetLastWriteTimeUtc(oldOrphan, ctx.Time.UtcNow.UtcDateTime.AddHours(-30));
        File.SetLastWriteTimeUtc(recentOrphan, ctx.Time.UtcNow.UtcDateTime.AddHours(-1));

        var settings = new SettingsService(ctx.SettingsRepository);
        var recovery = new RecoveryService(ctx.RunRepository, ctx.ProfileRepository, settings, NullLogger<RecoveryService>.Instance, ctx.Time);
        await recovery.RecoverAsync(CancellationToken.None);

        var storedRunning = await ctx.RunRepository.GetByIdAsync(running.Id, CancellationToken.None);
        var storedQueued = await ctx.RunRepository.GetByIdAsync(queued.Id, CancellationToken.None);
        Assert.Equal(RunStatus.Failed, storedRunning!.Status);
        Assert.Equal(ErrorCodes.AppInterrupted, storedRunning.ErrorCode);
        Assert.NotNull(storedRunning.FinishedAtUtc);
        Assert.Null(storedRunning.PartialPath);
        Assert.Equal(RunStatus.Failed, storedQueued!.Status);
        Assert.Equal(ErrorCodes.AppInterrupted, storedQueued.ErrorCode);
        Assert.Empty(await ctx.RunRepository.GetActiveRunsAsync(CancellationToken.None));

        Assert.False(File.Exists(runningPartial));
        Assert.False(File.Exists(queuedPartial));
        Assert.False(File.Exists(oldOrphan));
        Assert.True(File.Exists(recentOrphan));
        Assert.True(File.Exists(unrelated));
    }
}

public class DumpToolServiceTests
{
    [Fact]
    public async Task ValidatePathAsync_ParsesMySqlAndMariaDbVersionOutput()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "dbackup-tool-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var mysqlScript = Path.Combine(root, "mysqldump");
            await File.WriteAllTextAsync(mysqlScript, "#!/bin/sh\necho \"mysqldump  Ver 8.4.13 for Linux on x86_64 (MySQL Community Server - GPL)\"\n");
            File.SetUnixFileMode(mysqlScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var settings = new FakeSettingsService();
            var service = new DumpToolService(settings, NullLogger<DumpToolService>.Instance, root);

            var info = await service.ValidatePathAsync(mysqlScript, CancellationToken.None);
            Assert.True(info.Available);
            Assert.Equal("8.4.13", info.Version);
            Assert.Equal("MySQL", info.Flavor);

            var mariaScript = Path.Combine(root, "mariadb-dump");
            await File.WriteAllTextAsync(mariaScript, "#!/bin/sh\necho \"mariadb-dump  Ver 10.11.6-MariaDB for Linux on x86_64\"\n");
            File.SetUnixFileMode(mariaScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var maria = await service.ValidatePathAsync(mariaScript, CancellationToken.None);
            Assert.True(maria.Available);
            Assert.Equal("10.11.6-MariaDB", maria.Version);
            Assert.Equal("MariaDB", maria.Flavor);

            var missing = await service.ValidatePathAsync(Path.Combine(root, "nope"), CancellationToken.None);
            Assert.False(missing.Available);
            Assert.Equal(ErrorCodes.ToolNotFound, missing.ErrorCode);

            var invalidScript = Path.Combine(root, "not-a-dump");
            await File.WriteAllTextAsync(invalidScript, "#!/bin/sh\necho \"hello\"\n");
            File.SetUnixFileMode(invalidScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var invalid = await service.ValidatePathAsync(invalidScript, CancellationToken.None);
            Assert.False(invalid.Available);
            Assert.Equal(ErrorCodes.ToolInvalid, invalid.ErrorCode);

            // Bundled discovery: file in tools dir is preferred when settings path is empty.
            settings.Value.DumpToolPath = null;
            var bundled = await service.ResolveAsync(CancellationToken.None);
            Assert.True(bundled.Available);
            Assert.Equal(mysqlScript, bundled.Path);

            settings.Value.DumpToolPath = mariaScript;
            var configured = await service.ResolveAsync(CancellationToken.None);
            Assert.Equal("MariaDB", configured.Flavor);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

public class LinuxSecretStoreTests
{
    [Fact]
    public async Task StoreRetrieveDelete_WorksWhenSecretServiceAvailable()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var store = new LinuxSecretServiceStore(NullLogger<LinuxSecretServiceStore>.Instance);
        var status = await store.GetStatusAsync(CancellationToken.None);
        if (!status.Available)
        {
            return;
        }

        var secretRef = $"dbackup-test-{Guid.NewGuid():N}";
        try
        {
            await store.StoreAsync(secretRef, "p@ss word rahasia", CancellationToken.None);
            Assert.Equal("p@ss word rahasia", await store.RetrieveAsync(secretRef, CancellationToken.None));
            await store.DeleteAsync(secretRef, CancellationToken.None);
            Assert.Null(await store.RetrieveAsync(secretRef, CancellationToken.None));
        }
        finally
        {
            try { await store.DeleteAsync(secretRef, CancellationToken.None); } catch { }
        }
    }
}

public class QuartzBackupSchedulerTests
{
    [Fact]
    public async Task Scheduler_RegistersReschedulesAndRemovesProfileCron()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddQuartz(builder =>
        {
            builder.ConfigureScheduler(options => options.InstanceName = "DBackupTestScheduler");
            builder.UseInMemoryStore(options => options.MisfireThreshold = TimeSpan.FromSeconds(30));
            builder.UseDefaultThreadPool(options => options.MaxConcurrency = 2);
            builder.AddJobType<BackupJob>(ServiceLifetime.Transient);
        });
        services.AddSingleton<IBackupCoordinator>(new NoOpCoordinator());
        await using var provider = services.BuildServiceProvider();
        var scheduler = new QuartzBackupScheduler(
            provider.GetRequiredService<ISchedulerFactory>(),
            provider.GetRequiredService<IBackupCoordinator>(),
            NullLogger<QuartzBackupScheduler>.Instance);
        var ct = CancellationToken.None;

        try
        {
            await scheduler.StartAsync(ct);
            Assert.True(scheduler.IsStarted);

            var profile = new BackupProfile
            {
                Id = Guid.NewGuid(),
                Name = "Terjadwal",
                Host = "127.0.0.1",
                Port = 3306,
                DatabaseName = "billing",
                Username = "backup",
                SecretRef = "ref",
                OutputDirectory = Path.GetTempPath(),
                FileNamePattern = FileNamePattern.DefaultPattern,
                SelectedTables = ["users"],
                ScheduleEnabled = true,
                ScheduleKind = ScheduleKind.Daily,
                ScheduleTime = new TimeOnly(2, 0),
                TimeZoneId = "UTC",
                IsEnabled = true
            };

            await scheduler.RescheduleAsync(profile, ct);
            Assert.Equal(1, scheduler.ScheduledJobCount);
            var next = await scheduler.GetNextRunAsync(profile.Id, ct);
            Assert.NotNull(next);
            Assert.Equal(2, next!.Value.UtcDateTime.Hour);
            Assert.Equal(0, next.Value.UtcDateTime.Minute);

            profile.ScheduleTime = new TimeOnly(4, 30);
            profile.ScheduleKind = ScheduleKind.Weekly;
            profile.ScheduleDays = [DayOfWeek.Monday];
            await scheduler.RescheduleAsync(profile, ct);
            Assert.Equal(1, scheduler.ScheduledJobCount);
            var weekly = await scheduler.GetNextRunAsync(profile.Id, ct);
            Assert.NotNull(weekly);
            Assert.Equal(DayOfWeek.Monday, weekly!.Value.UtcDateTime.DayOfWeek);
            Assert.Equal(4, weekly.Value.UtcDateTime.Hour);
            Assert.Equal(30, weekly.Value.UtcDateTime.Minute);

            profile.IsEnabled = false;
            await scheduler.RescheduleAsync(profile, ct);
            Assert.Equal(0, scheduler.ScheduledJobCount);
            Assert.Null(await scheduler.GetNextRunAsync(profile.Id, ct));

            profile.IsEnabled = true;
            await scheduler.RescheduleAsync(profile, ct);
            Assert.Equal(1, scheduler.ScheduledJobCount);
            await scheduler.RemoveAsync(profile.Id, ct);
            Assert.Equal(0, scheduler.ScheduledJobCount);
            Assert.Null(await scheduler.GetNextRunAsync(profile.Id, ct));
        }
        finally
        {
            await scheduler.StopAsync(CancellationToken.None);
        }
    }

    private sealed class NoOpCoordinator : IBackupCoordinator
    {
        public event EventHandler<BackupProgress>? ProgressChanged
        {
            add { }
            remove { }
        }

        public bool HasActiveRuns => false;
        public int ActiveCount => 0;
        public IReadOnlyList<ActiveBackupInfo> GetActive() => [];
        public Task<BackupRun> RunAsync(Guid profileId, TriggerType trigger, CancellationToken ct = default)
            => Task.FromResult(new BackupRun { Id = Guid.NewGuid(), ProfileId = profileId, TriggerType = trigger, Status = RunStatus.Succeeded });
        public Task CancelAsync(Guid runId, CancellationToken ct = default) => Task.CompletedTask;
        public int CancelAll() => 0;
    }
}
