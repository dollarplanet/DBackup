using BackupManager.Application;
using BackupManager.Domain;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Quartz;

namespace BackupManager.Infrastructure;

public sealed class BackupJob : IJob
{
    private readonly IBackupCoordinator _coordinator;
    private readonly ILogger<BackupJob> _logger;

    public BackupJob(IBackupCoordinator coordinator, ILogger<BackupJob> logger)
    {
        _coordinator = coordinator;
        _logger = logger;
    }

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        var raw = context.MergedJobDataMap.TryGetValue("ProfileId", out var value) ? Convert.ToString(value) : null;
        if (!Guid.TryParse(raw, out var profileId))
        {
            _logger.LogError("Job terjadwal tidak memiliki ProfileId yang valid.");
            return;
        }

        try
        {
            var run = await _coordinator.RunAsync(profileId, TriggerType.Scheduled, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Backup terjadwal selesai. ProfileId={ProfileId} RunId={RunId} Status={Status}",
                profileId, run.Id, run.Status);
        }
        catch (BackupOperationException ex) when (ex.ErrorCode == ErrorCodes.BackupAlreadyRunning)
        {
            _logger.LogInformation("Backup terjadwal dilewati karena profil {ProfileId} masih memiliki backup aktif.", profileId);
        }
        catch (BackupOperationException ex)
        {
            _logger.LogWarning("Backup terjadwal dilewati untuk profil {ProfileId}: {ErrorCode} {Message}",
                profileId, ex.ErrorCode, ex.SafeMessage);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Backup terjadwal dibatalkan untuk profil {ProfileId}.", profileId);
        }
        catch (Exception ex)
        {
            _logger.LogError("Backup terjadwal gagal karena kesalahan tak terduga untuk profil {ProfileId}: {ExceptionType}",
                profileId, ex.GetType().Name);
        }
    }
}

public sealed class QuartzBackupScheduler : IBackupScheduler
{
    private const string JobGroup = "backup-profiles";

    private readonly ISchedulerFactory _schedulerFactory;
    private readonly IBackupCoordinator _coordinator;
    private readonly ILogger<QuartzBackupScheduler> _logger;
    private readonly SemaphoreSlim _mutex = new(1, 1);
    private readonly HashSet<Guid> _scheduledProfiles = new();
    private IScheduler? _scheduler;
    private bool _started;

    public QuartzBackupScheduler(
        ISchedulerFactory schedulerFactory,
        IBackupCoordinator coordinator,
        ILogger<QuartzBackupScheduler> logger)
    {
        _schedulerFactory = schedulerFactory;
        _coordinator = coordinator;
        _logger = logger;
    }

    public bool IsStarted => _started;

    public int ScheduledJobCount
    {
        get
        {
            lock (_scheduledProfiles)
            {
                return _scheduledProfiles.Count;
            }
        }
    }

    public async Task StartAsync(CancellationToken ct)
    {
        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_started)
            {
                return;
            }

            _scheduler = await _schedulerFactory.GetScheduler(ct).ConfigureAwait(false);
            await _scheduler.Start(ct).ConfigureAwait(false);
            _started = true;
            _logger.LogInformation("Scheduler Quartz dimulai. Instance={InstanceName}", _scheduler.SchedulerName);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        await _mutex.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_scheduler is null || !_started)
            {
                return;
            }

            try
            {
                await _scheduler.Shutdown(waitForJobsToComplete: true, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("Batas waktu shutdown scheduler tercapai; backup aktif dibatalkan.");
                _coordinator.CancelAll();
                try
                {
                    await Task.Delay(1500, CancellationToken.None).ConfigureAwait(false);
                    await _scheduler.Shutdown(waitForJobsToComplete: false, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Shutdown paksa scheduler melaporkan {ExceptionType}.", ex.GetType().Name);
                }
            }

            _started = false;
            _scheduler = null;
            lock (_scheduledProfiles)
            {
                _scheduledProfiles.Clear();
            }

            _logger.LogInformation("Scheduler Quartz dihentikan.");
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task RescheduleAsync(BackupProfile profile, CancellationToken ct)
    {
        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var scheduler = await EnsureSchedulerAsync(ct).ConfigureAwait(false);
            var jobKey = BuildJobKey(profile.Id);
            string? cron = null;
            var shouldSchedule = profile.IsEnabled && profile.ScheduleEnabled && profile.SelectedTables.Count > 0 &&
                ScheduleCron.TryBuild(profile, out cron, out _);

            if (!shouldSchedule || cron is null)
            {
                await RemoveCoreAsync(scheduler, profile.Id, ct).ConfigureAwait(false);
                return;
            }

            var timeZone = ScheduleCron.ResolveTimeZone(profile.TimeZoneId);
            var jobDetail = JobBuilder.Create<BackupJob>()
                .WithIdentity(jobKey)
                .UsingJobData("ProfileId", profile.Id.ToString("D"))
                .Build();
            var trigger = TriggerBuilder.Create(TimeProvider.System)
                .WithIdentity(BuildTriggerKey(profile.Id))
                .ForJob(jobKey)
                .WithCronSchedule(cron, builder => builder
                    .InTimeZone(timeZone)
                    .WithMisfireInstruction(CronTriggerMisfireInstruction.DoNothing))
                .Build();

            if (await scheduler.Exists(jobKey, ct).ConfigureAwait(false))
            {
                await scheduler.DeleteJob(jobKey, ct).ConfigureAwait(false);
            }

            await scheduler.ScheduleJob(jobDetail, trigger, new ScheduleJobOptions(), ct).ConfigureAwait(false);
            lock (_scheduledProfiles)
            {
                _scheduledProfiles.Add(profile.Id);
            }

            _logger.LogInformation("Jadwal profil terdaftar. ProfileId={ProfileId} Cron={Cron} TimeZone={TimeZone} NextRunUtc={NextRun}",
                profile.Id, cron, timeZone.Id, trigger.NextFireTimeUtc);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task RemoveAsync(Guid profileId, CancellationToken ct)
    {
        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_scheduler is null || !_started)
            {
                lock (_scheduledProfiles)
                {
                    _scheduledProfiles.Remove(profileId);
                }

                return;
            }

            await RemoveCoreAsync(_scheduler, profileId, ct).ConfigureAwait(false);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task<DateTimeOffset?> GetNextRunAsync(Guid profileId, CancellationToken ct)
    {
        var scheduler = _scheduler;
        if (scheduler is null || !_started)
        {
            return null;
        }

        try
        {
            var trigger = await scheduler.GetTrigger(BuildTriggerKey(profileId), ct).ConfigureAwait(false);
            return trigger?.NextFireTimeUtc;
        }
        catch (SchedulerException ex)
        {
            _logger.LogDebug("Tidak dapat membaca next fire time: {Message}", ex.Message);
            return null;
        }
    }

    private async Task RemoveCoreAsync(IScheduler scheduler, Guid profileId, CancellationToken ct)
    {
        var jobKey = BuildJobKey(profileId);
        if (await scheduler.Exists(jobKey, ct).ConfigureAwait(false))
        {
            await scheduler.DeleteJob(jobKey, ct).ConfigureAwait(false);
        }

        bool removed;
        lock (_scheduledProfiles)
        {
            removed = _scheduledProfiles.Remove(profileId);
        }

        if (removed)
        {
            _logger.LogInformation("Jadwal profil dihapus. ProfileId={ProfileId}", profileId);
        }
    }

    private async Task<IScheduler> EnsureSchedulerAsync(CancellationToken ct)
    {
        if (_scheduler is null || !_started)
        {
            _scheduler ??= await _schedulerFactory.GetScheduler(ct).ConfigureAwait(false);
            if (!_started)
            {
                await _scheduler.Start(ct).ConfigureAwait(false);
                _started = true;
            }
        }

        return _scheduler;
    }

    private static JobKey BuildJobKey(Guid profileId) => new($"profile:{profileId:D}", JobGroup);

    private static TriggerKey BuildTriggerKey(Guid profileId) => new($"profile-trigger:{profileId:D}", JobGroup);
}

public sealed class StartupHostedService : IHostedService
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly IProfileRepository _profiles;
    private readonly IBackupScheduler _scheduler;
    private readonly RecoveryService _recovery;
    private readonly IAppSettingsService _settings;
    private readonly IUploadJobRepository _uploads;
    private readonly ILogger<StartupHostedService> _logger;

    public StartupHostedService(
        SqliteConnectionFactory connectionFactory,
        IProfileRepository profiles,
        IBackupScheduler scheduler,
        RecoveryService recovery,
        IAppSettingsService settings,
        IUploadJobRepository uploads,
        ILogger<StartupHostedService> logger)
    {
        _connectionFactory = connectionFactory;
        _profiles = profiles;
        _scheduler = scheduler;
        _recovery = recovery;
        _settings = settings;
        _uploads = uploads;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("DBackup dimulai. Menyiapkan database lokal.");
        await SqliteDatabaseInitializer.InitializeAsync(_connectionFactory, cancellationToken).ConfigureAwait(false);
        await _recovery.RecoverAsync(cancellationToken).ConfigureAwait(false);
        await _uploads.ResetUploadingAsync(cancellationToken).ConfigureAwait(false);

        await _scheduler.StartAsync(cancellationToken).ConfigureAwait(false);
        var profiles = await _profiles.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var registered = 0;
        foreach (var profile in profiles)
        {
            try
            {
                await _scheduler.RescheduleAsync(profile, cancellationToken).ConfigureAwait(false);
                if (profile.IsEnabled && profile.ScheduleEnabled)
                {
                    registered++;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError("Gagal mendaftarkan jadwal profil {ProfileId}: {ExceptionType}", profile.Id, ex.GetType().Name);
            }
        }

        _logger.LogInformation("Startup selesai. Profil={ProfileCount} JadwalAktif={ScheduledCount}", profiles.Count, registered);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("DBackup dihentikan. Menunggu backup aktif selesai.");
        var settings = await _settings.GetAsync(CancellationToken.None).ConfigureAwait(false);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(settings.ShutdownTimeoutSeconds));
        try
        {
            await _scheduler.StopAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Shutdown melewati batas waktu {Timeout} detik.", settings.ShutdownTimeoutSeconds);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Shutdown scheduler melaporkan {ExceptionType}.", ex.GetType().Name);
        }
    }
}
