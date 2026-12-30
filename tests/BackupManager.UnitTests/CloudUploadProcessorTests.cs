using BackupManager.Application;
using BackupManager.Domain;
using BackupManager.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BackupManager.UnitTests;

internal sealed class InMemoryUploadJobRepository : IUploadJobRepository
{
    private readonly Dictionary<Guid, BackupUploadJob> _jobs = new();
    private readonly object _gate = new();

    public Task AddAsync(BackupUploadJob job, CancellationToken ct)
    {
        lock (_gate)
        {
            _jobs.TryAdd(job.RunId, Clone(job));
        }

        return Task.CompletedTask;
    }

    public Task<BackupUploadJob?> GetAsync(Guid runId, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(_jobs.TryGetValue(runId, out var job) ? Clone(job) : null);
        }
    }

    public Task<IReadOnlyDictionary<Guid, BackupUploadJob>> GetByRunIdsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyDictionary<Guid, BackupUploadJob> result = runIds
                .Where(_jobs.ContainsKey)
                .Distinct()
                .ToDictionary(id => id, id => Clone(_jobs[id]));
            return Task.FromResult(result);
        }
    }

    public Task<IReadOnlyList<BackupUploadJob>> GetDueAsync(DateTime nowUtc, int limit, CancellationToken ct)
    {
        lock (_gate)
        {
            IReadOnlyList<BackupUploadJob> result = _jobs.Values
                .Where(j => j.Status == BackupUploadStatus.Pending &&
                            (j.NextAttemptAtUtc is null || j.NextAttemptAtUtc <= nowUtc))
                .OrderBy(j => j.CreatedAtUtc)
                .Take(limit)
                .Select(Clone)
                .ToList();
            return Task.FromResult(result);
        }
    }

    public Task UpdateAsync(BackupUploadJob job, CancellationToken ct)
    {
        lock (_gate)
        {
            _jobs[job.RunId] = Clone(job);
        }

        return Task.CompletedTask;
    }

    public Task ResetUploadingAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            foreach (var job in _jobs.Values.Where(j => j.Status == BackupUploadStatus.Uploading))
            {
                job.Status = BackupUploadStatus.Pending;
                job.StartedAtUtc = null;
                job.NextAttemptAtUtc = null;
            }
        }

        return Task.CompletedTask;
    }

    private static BackupUploadJob Clone(BackupUploadJob job) => new()
    {
        RunId = job.RunId,
        ProfileId = job.ProfileId,
        ProfileName = job.ProfileName,
        FilePath = job.FilePath,
        BackupCreatedAtUtc = job.BackupCreatedAtUtc,
        Status = job.Status,
        AttemptCount = job.AttemptCount,
        NextAttemptAtUtc = job.NextAttemptAtUtc,
        StartedAtUtc = job.StartedAtUtc,
        CompletedAtUtc = job.CompletedAtUtc,
        LastErrorCode = job.LastErrorCode,
        SafeErrorMessage = job.SafeErrorMessage,
        RemoteFileName = job.RemoteFileName,
        CreatedAtUtc = job.CreatedAtUtc,
        UpdatedAtUtc = job.UpdatedAtUtc
    };
}

internal sealed class FakeCloudUploadClient : ICloudUploadClient
{
    public Func<CloudUploadRequest, CloudUploadResult> Handler { get; set; }
        = _ => CloudUploadResult.Success();

    public List<CloudUploadRequest> Requests { get; } = new();

    public Task<CloudUploadResult> UploadAsync(CloudUploadRequest request, CancellationToken ct)
    {
        Requests.Add(request);
        return Task.FromResult(Handler(request));
    }
}

internal sealed class TemporaryUploadFile : IDisposable
{
    private readonly string _directory;

    public TemporaryUploadFile(string content = "-- dump data")
    {
        _directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dbackup-upload-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        Path = System.IO.Path.Combine(_directory, "billing.sql");
        File.WriteAllText(Path, content);
    }

    public string Path { get; }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}

public class BackupUploadProcessorTests
{
    private static BackupUploadJob NewJob(string filePath, Guid? runId = null, DateTime? now = null)
    {
        var timestamp = now ?? new DateTime(2026, 12, 30, 10, 0, 0, DateTimeKind.Utc);
        return new BackupUploadJob
        {
            RunId = runId ?? Guid.NewGuid(),
            ProfileId = Guid.NewGuid(),
            ProfileName = "Billing Harian",
            FilePath = filePath,
            BackupCreatedAtUtc = timestamp.AddMinutes(-1),
            Status = BackupUploadStatus.Pending,
            CreatedAtUtc = timestamp,
            UpdatedAtUtc = timestamp
        };
    }

    private static AppSettings EnabledSettings() => new()
    {
        CloudApiBaseUrl = "https://backup.example.test",
        CloudInstanceName = "Viovera"
    };

    private static (BackupUploadProcessor Processor, InMemoryUploadJobRepository Jobs, FakeCloudUploadClient Client, FakeSettingsService Settings, FakeSecretStore Secrets, FakeTimeProvider Time)
        CreateProcessor()
    {
        var jobs = new InMemoryUploadJobRepository();
        var settings = new FakeSettingsService { Value = EnabledSettings() };
        var secrets = new FakeSecretStore();
        secrets.Secrets[CloudUploadSettings.ApiKeySecretRef] = "api-key-rahasia";
        var client = new FakeCloudUploadClient();
        var time = new FakeTimeProvider
        {
            UtcNow = new DateTimeOffset(2026, 12, 30, 10, 0, 0, TimeSpan.Zero)
        };
        var processor = new BackupUploadProcessor(
            jobs,
            settings,
            secrets,
            client,
            NullLogger<BackupUploadProcessor>.Instance,
            time);
        return (processor, jobs, client, settings, secrets, time);
    }

    [Fact]
    public async Task ProcessDue_Success_MarksSucceededAndPassesContractFields()
    {
        using var file = new TemporaryUploadFile();
        var (processor, jobs, client, _, _, time) = CreateProcessor();
        var job = NewJob(file.Path, now: time.UtcNow.UtcDateTime);
        await jobs.AddAsync(job, CancellationToken.None);
        client.Handler = _ => CloudUploadResult.Success("billing.sql");

        var processed = await processor.ProcessDueAsync(CancellationToken.None);

        Assert.Equal(1, processed);
        var stored = await jobs.GetAsync(job.RunId, CancellationToken.None);
        Assert.NotNull(stored);
        Assert.Equal(BackupUploadStatus.Succeeded, stored!.Status);
        Assert.Equal("billing.sql", stored.RemoteFileName);
        Assert.Null(stored.LastErrorCode);
        Assert.NotNull(stored.CompletedAtUtc);
        var request = Assert.Single(client.Requests);
        Assert.Equal("VIOVERA", request.InstanceName);
        Assert.Equal("api-key-rahasia", request.ApiKey);
        Assert.Equal(job.ProfileId, request.ProfileId);
        Assert.Equal("Billing Harian", request.ProfileName);
        Assert.Equal("https://backup.example.test/api/v1/backups", request.Endpoint.ToString());
    }

    [Fact]
    public async Task ProcessDue_TransientFailures_UseBackoffAndFailAfterMaxAttempts()
    {
        using var file = new TemporaryUploadFile();
        var (processor, jobs, client, _, _, time) = CreateProcessor();
        var job = NewJob(file.Path, now: time.UtcNow.UtcDateTime);
        await jobs.AddAsync(job, CancellationToken.None);
        client.Handler = _ => CloudUploadResult.Transient(CloudUploadErrorCodes.Network, "Jaringan putus.");
        var start = time.UtcNow.UtcDateTime;

        await processor.ProcessDueAsync(CancellationToken.None);
        var first = await jobs.GetAsync(job.RunId, CancellationToken.None);
        Assert.Equal(BackupUploadStatus.Pending, first!.Status);
        Assert.Equal(1, first.AttemptCount);
        Assert.Equal(start.AddSeconds(5), first.NextAttemptAtUtc);

        time.UtcNow = time.UtcNow.AddSeconds(4);
        Assert.Equal(0, await processor.ProcessDueAsync(CancellationToken.None));

        for (var i = 0; i < 4; i++)
        {
            time.UtcNow = time.UtcNow.AddHours(1);
            await processor.ProcessDueAsync(CancellationToken.None);
        }

        var failed = await jobs.GetAsync(job.RunId, CancellationToken.None);
        Assert.Equal(BackupUploadStatus.Failed, failed!.Status);
        Assert.Equal(CloudUploadSettings.MaxAttempts, failed.AttemptCount);
        Assert.Equal(CloudUploadSettings.MaxAttempts, client.Requests.Count);
        Assert.Equal(CloudUploadErrorCodes.Network, failed.LastErrorCode);
        Assert.Null(failed.NextAttemptAtUtc);
        Assert.NotNull(failed.CompletedAtUtc);
    }

    [Fact]
    public async Task ProcessDue_PermanentAuthFailure_DoesNotRetry()
    {
        using var file = new TemporaryUploadFile();
        var (processor, jobs, client, _, _, time) = CreateProcessor();
        var job = NewJob(file.Path, now: time.UtcNow.UtcDateTime);
        await jobs.AddAsync(job, CancellationToken.None);
        client.Handler = _ => CloudUploadResult.Permanent(CloudUploadErrorCodes.AuthenticationFailed, "Autentikasi gagal.");

        await processor.ProcessDueAsync(CancellationToken.None);
        time.UtcNow = time.UtcNow.AddHours(1);
        await processor.ProcessDueAsync(CancellationToken.None);

        var stored = await jobs.GetAsync(job.RunId, CancellationToken.None);
        Assert.Equal(BackupUploadStatus.Failed, stored!.Status);
        Assert.Single(client.Requests);
        Assert.Equal(CloudUploadErrorCodes.AuthenticationFailed, stored.LastErrorCode);
    }

    [Fact]
    public async Task ProcessDue_MissingApiKey_FailsConfigurationWithoutCallingClient()
    {
        using var file = new TemporaryUploadFile();
        var (processor, jobs, client, _, secrets, time) = CreateProcessor();
        secrets.Secrets.Clear();
        var job = NewJob(file.Path, now: time.UtcNow.UtcDateTime);
        await jobs.AddAsync(job, CancellationToken.None);

        await processor.ProcessDueAsync(CancellationToken.None);

        var stored = await jobs.GetAsync(job.RunId, CancellationToken.None);
        Assert.Equal(BackupUploadStatus.Failed, stored!.Status);
        Assert.Equal(CloudUploadErrorCodes.Configuration, stored.LastErrorCode);
        Assert.Contains("API key", stored.SafeErrorMessage);
        Assert.Empty(client.Requests);
    }

    [Fact]
    public async Task ProcessDue_MissingLocalFile_FailsWithoutCallingClient()
    {
        var (processor, jobs, client, _, _, time) = CreateProcessor();
        var job = NewJob(Path.Combine(Path.GetTempPath(), $"tidak-ada-{Guid.NewGuid():N}.sql"), now: time.UtcNow.UtcDateTime);
        await jobs.AddAsync(job, CancellationToken.None);

        await processor.ProcessDueAsync(CancellationToken.None);

        var stored = await jobs.GetAsync(job.RunId, CancellationToken.None);
        Assert.Equal(BackupUploadStatus.Failed, stored!.Status);
        Assert.Equal(CloudUploadErrorCodes.FileMissing, stored.LastErrorCode);
        Assert.Empty(client.Requests);
    }

    [Fact]
    public async Task ProcessDue_IncompleteGlobalConfiguration_FailsJob()
    {
        using var file = new TemporaryUploadFile();
        var (processor, jobs, client, settings, _, time) = CreateProcessor();
        settings.Value.CloudApiBaseUrl = null;
        settings.Value.CloudInstanceName = null;
        var job = NewJob(file.Path, now: time.UtcNow.UtcDateTime);
        await jobs.AddAsync(job, CancellationToken.None);

        await processor.ProcessDueAsync(CancellationToken.None);
        var stored = await jobs.GetAsync(job.RunId, CancellationToken.None);
        Assert.Equal(BackupUploadStatus.Failed, stored!.Status);
        Assert.Equal(CloudUploadErrorCodes.Configuration, stored.LastErrorCode);
        Assert.Empty(client.Requests);
    }
}

public class CloudUploadCompositionTests
{
    [Fact]
    public void DependencyInjection_ResolvesCoordinatorQueueProcessorAndWorker()
    {
        var root = Path.Combine(Path.GetTempPath(), "dbackup-di-tests", Guid.NewGuid().ToString("N"));
        var paths = new TestAppPaths(root);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddApplication();
        services.AddInfrastructure(paths);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });

        Assert.NotNull(provider.GetRequiredService<IBackupCoordinator>());
        Assert.NotNull(provider.GetRequiredService<ProfileService>());
        Assert.NotNull(provider.GetRequiredService<IBackupUploadQueue>());
        Assert.NotNull(provider.GetRequiredService<IBackupUploadService>());
        Assert.NotNull(provider.GetRequiredService<BackupUploadProcessor>());
        Assert.NotNull(provider.GetRequiredService<ICloudUploadClient>());
        Assert.NotNull(provider.GetRequiredService<IUploadJobRepository>());
        Assert.Contains(provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>(),
            service => service is BackupUploadWorker);
    }

    private sealed class TestAppPaths : IAppPaths
    {
        public TestAppPaths(string root)
        {
            AppDataDirectory = root;
            DatabasePath = Path.Combine(root, "dbackup.db");
            LogsDirectory = Path.Combine(root, "logs");
        }

        public string AppDataDirectory { get; }
        public string DatabasePath { get; }
        public string LogsDirectory { get; }
    }
}

public class BackupUploadQueueStorageTests
{
    [Fact]
    public async Task BackupCoordinator_EnqueuesSuccessfulBackupWhenProfileAutoUploadEnabled()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = ctx.NewProfile("Billing Auto Upload");
        profile.AutoUploadEnabled = true;
        await ctx.AddProfileAsync(profile);
        ctx.Settings.Value = new AppSettings
        {
            CloudApiBaseUrl = "https://backup.example.test",
            CloudInstanceName = "Viovera"
        };
        var queue = new BackupUploadQueue(
            ctx.UploadRepository,
            ctx.ProfileRepository,
            NullLogger<BackupUploadQueue>.Instance,
            ctx.Time);
        var coordinator = ctx.CreateCoordinator(queue);

        var run = await coordinator.RunAsync(profile.Id, TriggerType.Manual);

        Assert.Equal(RunStatus.Succeeded, run.Status);
        var job = await ctx.UploadRepository.GetAsync(run.Id, CancellationToken.None);
        Assert.NotNull(job);
        Assert.Equal(BackupUploadStatus.Pending, job!.Status);
        Assert.Equal(run.OutputPath, job.FilePath);
        Assert.Equal(profile.Name, job.ProfileName);
        Assert.Equal(run.OutputBytes, new FileInfo(job.FilePath).Length);
    }

    [Fact]
    public async Task BackupCoordinator_DoesNotEnqueueWhenProfileAutoUploadDisabled()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = await ctx.AddProfileAsync(ctx.NewProfile("Billing Tanpa Auto Upload"));
        ctx.Settings.Value = new AppSettings
        {
            CloudApiBaseUrl = "https://backup.example.test",
            CloudInstanceName = "Viovera"
        };
        var queue = new BackupUploadQueue(
            ctx.UploadRepository,
            ctx.ProfileRepository,
            NullLogger<BackupUploadQueue>.Instance,
            ctx.Time);
        var coordinator = ctx.CreateCoordinator(queue);

        var run = await coordinator.RunAsync(profile.Id, TriggerType.Manual);

        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Null(await ctx.UploadRepository.GetAsync(run.Id, CancellationToken.None));
    }

    [Fact]
    public async Task Queue_PersistsJob_RetriesFailed_ResetsUploading_AndSkipsWhenDisabled()
    {
        await using var ctx = await TestContext.CreateAsync();
        using var file = new TemporaryUploadFile();
        var disabledProfile = await ctx.AddProfileAsync(ctx.NewProfile("Billing Tanpa Upload"), password: null);
        var profile = ctx.NewProfile("Billing Upload");
        profile.AutoUploadEnabled = true;
        await ctx.AddProfileAsync(profile, password: null);
        var run = new BackupRun
        {
            Id = Guid.NewGuid(),
            ProfileId = profile.Id,
            TriggerType = TriggerType.Manual,
            Status = RunStatus.Succeeded,
            CreatedAtUtc = ctx.Time.UtcNow.UtcDateTime.AddMinutes(-1),
            StartedAtUtc = ctx.Time.UtcNow.UtcDateTime,
            FinishedAtUtc = ctx.Time.UtcNow.UtcDateTime,
            OutputPath = file.Path,
            OutputBytes = new FileInfo(file.Path).Length
        };
        await ctx.RunRepository.AddAsync(run, CancellationToken.None);
        ctx.Settings.Value = new AppSettings
        {
            CloudApiBaseUrl = "https://backup.example.test",
            CloudInstanceName = "Viovera"
        };
        var queue = new BackupUploadQueue(
            ctx.UploadRepository,
            ctx.ProfileRepository,
            NullLogger<BackupUploadQueue>.Instance,
            ctx.Time);

        await queue.EnqueueForRunAsync(run, CancellationToken.None);
        await queue.EnqueueForRunAsync(run, CancellationToken.None);
        var job = await ctx.UploadRepository.GetAsync(run.Id, CancellationToken.None);
        Assert.NotNull(job);
        Assert.Equal(BackupUploadStatus.Pending, job!.Status);
        Assert.Equal("Billing Upload", job.ProfileName);
        Assert.Equal(run.StartedAtUtc, job.BackupCreatedAtUtc);

        job.Status = BackupUploadStatus.Failed;
        job.AttemptCount = 3;
        job.LastErrorCode = "X";
        job.NextAttemptAtUtc = ctx.Time.UtcNow.UtcDateTime;
        await ctx.UploadRepository.UpdateAsync(job, CancellationToken.None);
        Assert.True(await queue.RetryAsync(run.Id, CancellationToken.None));
        var retried = await ctx.UploadRepository.GetAsync(run.Id, CancellationToken.None);
        Assert.Equal(BackupUploadStatus.Pending, retried!.Status);
        Assert.Equal(0, retried.AttemptCount);
        Assert.Null(retried.LastErrorCode);
        Assert.Single(await ctx.UploadRepository.GetDueAsync(ctx.Time.UtcNow.UtcDateTime, 10, CancellationToken.None));

        retried.Status = BackupUploadStatus.Uploading;
        await ctx.UploadRepository.UpdateAsync(retried, CancellationToken.None);
        await ctx.UploadRepository.ResetUploadingAsync(CancellationToken.None);
        var reset = await ctx.UploadRepository.GetAsync(run.Id, CancellationToken.None);
        Assert.Equal(BackupUploadStatus.Pending, reset!.Status);
        Assert.Null(reset.StartedAtUtc);

        var disabledRun = new BackupRun
        {
            Id = Guid.NewGuid(),
            ProfileId = disabledProfile.Id,
            TriggerType = TriggerType.Manual,
            Status = RunStatus.Succeeded,
            CreatedAtUtc = ctx.Time.UtcNow.UtcDateTime,
            StartedAtUtc = ctx.Time.UtcNow.UtcDateTime,
            OutputPath = file.Path,
            OutputBytes = 1
        };
        await ctx.RunRepository.AddAsync(disabledRun, CancellationToken.None);
        await queue.EnqueueForRunAsync(disabledRun, CancellationToken.None);
        Assert.Null(await ctx.UploadRepository.GetAsync(disabledRun.Id, CancellationToken.None));
    }
}
