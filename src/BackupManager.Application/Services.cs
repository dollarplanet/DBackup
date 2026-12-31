using BackupManager.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BackupManager.Application;

public interface IAppSettingsService
{
    event EventHandler? Changed;
    Task<AppSettings> GetAsync(CancellationToken ct);
    Task SaveAsync(AppSettings settings, CancellationToken ct);
}

public sealed class SettingsService : IAppSettingsService
{
    private const string ParallelismKey = "GlobalParallelism";
    private const string DumpToolPathKey = "DumpToolPath";
    private const string ConnectTimeoutKey = "ConnectTimeoutSeconds";
    private const string ShutdownTimeoutKey = "ShutdownTimeoutSeconds";
    private const string PartialCleanupKey = "PartialCleanupHours";
    private const string CloudApiBaseUrlKey = "CloudApiBaseUrl";
    private const string CloudInstanceNameKey = "CloudInstanceName";
    private const string TrayModeEnabledKey = "TrayModeEnabled";

    private readonly IAppSettingsRepository _repository;
    private readonly SemaphoreSlim _mutex = new(1, 1);

    public SettingsService(IAppSettingsRepository repository)
    {
        _repository = repository;
    }

    public event EventHandler? Changed;

    public async Task<AppSettings> GetAsync(CancellationToken ct)
    {
        var values = await _repository.GetAllAsync(ct).ConfigureAwait(false);
        var settings = new AppSettings();
        if (values.TryGetValue(ParallelismKey, out var p) && int.TryParse(p, out var parallelism))
        {
            settings.GlobalParallelism = Math.Clamp(parallelism, 1, 10);
        }

        if (values.TryGetValue(DumpToolPathKey, out var toolPath) && !string.IsNullOrWhiteSpace(toolPath))
        {
            settings.DumpToolPath = toolPath;
        }

        if (values.TryGetValue(ConnectTimeoutKey, out var c) && int.TryParse(c, out var connectTimeout))
        {
            settings.ConnectTimeoutSeconds = Math.Clamp(connectTimeout, 1, 300);
        }

        if (values.TryGetValue(ShutdownTimeoutKey, out var s) && int.TryParse(s, out var shutdownTimeout))
        {
            settings.ShutdownTimeoutSeconds = Math.Clamp(shutdownTimeout, 5, 600);
        }

        if (values.TryGetValue(PartialCleanupKey, out var h) && int.TryParse(h, out var hours))
        {
            settings.PartialCleanupHours = Math.Clamp(hours, 1, 24 * 30);
        }

        if (values.TryGetValue(CloudApiBaseUrlKey, out var baseUrl) && !string.IsNullOrWhiteSpace(baseUrl))
        {
            settings.CloudApiBaseUrl = baseUrl;
        }

        if (values.TryGetValue(CloudInstanceNameKey, out var instanceName) && !string.IsNullOrWhiteSpace(instanceName))
        {
            settings.CloudInstanceName = CloudUploadSettings.NormalizeCloudInstanceName(instanceName);
        }

        if (values.TryGetValue(TrayModeEnabledKey, out var trayMode) && bool.TryParse(trayMode, out var trayModeEnabled))
        {
            settings.TrayModeEnabled = trayModeEnabled;
        }

        return settings;
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var errors = Validate(settings);
        if (errors.Count > 0)
        {
            throw new ProfileValidationException(errors);
        }

        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _repository.SetAsync(ParallelismKey, settings.GlobalParallelism.ToString(), ct).ConfigureAwait(false);
            await _repository.SetAsync(DumpToolPathKey, settings.DumpToolPath?.Trim() ?? string.Empty, ct).ConfigureAwait(false);
            await _repository.SetAsync(ConnectTimeoutKey, settings.ConnectTimeoutSeconds.ToString(), ct).ConfigureAwait(false);
            await _repository.SetAsync(ShutdownTimeoutKey, settings.ShutdownTimeoutSeconds.ToString(), ct).ConfigureAwait(false);
            await _repository.SetAsync(PartialCleanupKey, settings.PartialCleanupHours.ToString(), ct).ConfigureAwait(false);
            await _repository.SetAsync(CloudApiBaseUrlKey, settings.CloudApiBaseUrl?.Trim() ?? string.Empty, ct).ConfigureAwait(false);
            await _repository.SetAsync(
                CloudInstanceNameKey,
                CloudUploadSettings.NormalizeCloudInstanceName(settings.CloudInstanceName),
                ct).ConfigureAwait(false);
            await _repository.SetAsync(
                TrayModeEnabledKey,
                settings.TrayModeEnabled ? "true" : "false",
                ct).ConfigureAwait(false);
        }
        finally
        {
            _mutex.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public static List<string> Validate(AppSettings settings)
    {
        var errors = new List<string>();
        if (settings.GlobalParallelism is < 1 or > 10)
        {
            errors.Add("Batas backup paralel harus di antara 1 dan 10.");
        }

        if (settings.ConnectTimeoutSeconds is < 1 or > 300)
        {
            errors.Add("Timeout koneksi harus di antara 1 dan 300 detik.");
        }

        if (settings.ShutdownTimeoutSeconds is < 5 or > 600)
        {
            errors.Add("Timeout shutdown harus di antara 5 dan 600 detik.");
        }

        if (settings.PartialCleanupHours is < 1 or > 720)
        {
            errors.Add("Batas pembersihan file sementara harus di antara 1 dan 720 jam.");
        }

        errors.AddRange(CloudUploadSettings.ValidateCloudSettings(settings));
        return errors;
    }
}

public sealed class ProfileValidationException : Exception
{
    public ProfileValidationException(IReadOnlyList<string> errors)
        : base(string.Join(" ", errors))
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}

public sealed class ProfileService
{
    private readonly IProfileRepository _profiles;
    private readonly ISecretStore _secrets;
    private readonly IBackupScheduler _scheduler;
    private readonly ILogger<ProfileService> _logger;
    private readonly TimeProvider _time;
    private readonly IAppSettingsService? _settings;

    public ProfileService(
        IProfileRepository profiles,
        ISecretStore secrets,
        IBackupScheduler scheduler,
        ILogger<ProfileService> logger,
        TimeProvider? timeProvider = null,
        IAppSettingsService? settings = null)
    {
        _profiles = profiles;
        _secrets = secrets;
        _scheduler = scheduler;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
        _settings = settings;
    }

    public Task<IReadOnlyList<BackupProfile>> GetAllAsync(CancellationToken ct) => _profiles.GetAllAsync(ct);

    public Task<BackupProfile?> GetByIdAsync(Guid id, CancellationToken ct) => _profiles.GetByIdAsync(id, ct);

    public async Task<BackupProfile> SaveAsync(ProfileDraft draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var now = _time.GetUtcNow().UtcDateTime;
        var existing = draft.Id is null ? null : await _profiles.GetByIdAsync(draft.Id.Value, ct).ConfigureAwait(false);
        if (draft.Id is not null && existing is null)
        {
            throw new ProfileValidationException(["Profil yang akan diubah tidak ditemukan."]);
        }

        var id = draft.Id ?? Guid.NewGuid();
        var secretRef = existing?.SecretRef ?? $"dbackup-profile-{id:N}";
        var newPassword = draft.RemoveStoredPassword ? null : draft.NewPassword;
        var hasNewPassword = !string.IsNullOrEmpty(newPassword);
        var removingStoredPassword = !hasNewPassword && draft.RemoveStoredPassword;
        var errors = new List<string>();
        string? storedPassword = null;
        var hasStoredSecret = false;

        if (existing is not null && existing.HasPassword && !draft.RemoveStoredPassword)
        {
            try
            {
                storedPassword = await _secrets.RetrieveAsync(existing.SecretRef, ct).ConfigureAwait(false);
                hasStoredSecret = !string.IsNullOrEmpty(storedPassword);
            }
            catch (SecretStoreException ex)
            {
                if (!hasNewPassword)
                {
                    errors.Add(ex.SafeMessage);
                }
            }
        }

        var profile = draft.ToProfile(now, secretRef);
        profile.Id = id;
        profile.CreatedAtUtc = existing?.CreatedAtUtc ?? now;
        profile.LastRunAtUtc = existing?.LastRunAtUtc;
        profile.UpdatedAtUtc = now;

        errors.AddRange(ProfileValidator.Validate(profile, hasNewPassword, hasStoredSecret));
        if (profile.AutoUploadEnabled)
        {
            await ValidateAutoUploadConfigurationAsync(errors, ct).ConfigureAwait(false);
        }

        if (await _profiles.ExistsNameAsync(profile.Name, existing?.Id, ct).ConfigureAwait(false))
        {
            errors.Add("Nama profil sudah digunakan. Gunakan nama lain (tidak membedakan huruf besar/kecil).");
        }

        if (errors.Count > 0)
        {
            throw new ProfileValidationException(errors.Distinct().ToList());
        }

        if (hasNewPassword)
        {
            try
            {
                await _secrets.StoreAsync(secretRef, newPassword!, ct).ConfigureAwait(false);
            }
            catch (SecretStoreException ex)
            {
                throw new ProfileValidationException([ex.SafeMessage]);
            }
        }
        else if (removingStoredPassword && existing is not null && existing.HasPassword)
        {
            try
            {
                await _secrets.DeleteAsync(secretRef, ct).ConfigureAwait(false);
            }
            catch (SecretStoreException ex)
            {
                throw new ProfileValidationException([ex.SafeMessage]);
            }
        }

        try
        {
            if (existing is null)
            {
                await _profiles.AddAsync(profile, ct).ConfigureAwait(false);
            }
            else
            {
                await _profiles.UpdateAsync(profile, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            if (hasNewPassword && existing is null)
            {
                try { await _secrets.DeleteAsync(secretRef, CancellationToken.None).ConfigureAwait(false); } catch { }
            }
            else if (hasNewPassword && existing is not null && storedPassword is not null)
            {
                try { await _secrets.StoreAsync(secretRef, storedPassword, CancellationToken.None).ConfigureAwait(false); } catch { }
            }
            else if (removingStoredPassword && existing is not null && storedPassword is not null)
            {
                try { await _secrets.StoreAsync(secretRef, storedPassword, CancellationToken.None).ConfigureAwait(false); } catch { }
            }

            throw;
        }

        try
        {
            await _scheduler.RescheduleAsync(profile, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gagal mendaftarkan ulang jadwal untuk profil {ProfileId}", profile.Id);
        }

        _logger.LogInformation("Profil backup disimpan. ProfileId={ProfileId} ScheduleEnabled={ScheduleEnabled} Enabled={Enabled}",
            profile.Id, profile.ScheduleEnabled, profile.IsEnabled);
        return profile;
    }

    private async Task ValidateAutoUploadConfigurationAsync(List<string> errors, CancellationToken ct)
    {
        if (_settings is null)
        {
            errors.Add("Pengaturan upload global tidak dapat dibaca. Buka Pengaturan & Status lalu simpan ulang konfigurasi Web API.");
            return;
        }

        var settings = await _settings.GetAsync(ct).ConfigureAwait(false);
        var cloudErrors = CloudUploadSettings.ValidateCloudSettings(settings);
        if (string.IsNullOrWhiteSpace(settings.CloudApiBaseUrl))
        {
            cloudErrors.Add("URL dasar Web API wajib diisi di Pengaturan & Status sebelum auto upload diaktifkan pada profil.");
        }

        if (string.IsNullOrWhiteSpace(settings.CloudInstanceName))
        {
            cloudErrors.Add("Nama instance DBackup wajib diisi di Pengaturan & Status sebelum auto upload diaktifkan pada profil.");
        }

        cloudErrors = cloudErrors.Distinct().ToList();
        errors.AddRange(cloudErrors);
        if (cloudErrors.Count > 0)
        {
            return;
        }

        try
        {
            var apiKey = await _secrets.RetrieveAsync(CloudUploadSettings.ApiKeySecretRef, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                errors.Add("API key upload belum disimpan di Pengaturan & Status.");
            }
        }
        catch (SecretStoreException ex)
        {
            errors.Add(ex.SafeMessage);
        }
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        var existing = await _profiles.GetByIdAsync(id, ct).ConfigureAwait(false);
        if (existing is null)
        {
            return;
        }

        await _profiles.DeleteAsync(id, ct).ConfigureAwait(false);

        try
        {
            await _scheduler.RemoveAsync(id, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gagal menghapus jadwal untuk profil {ProfileId}", id);
        }

        try
        {
            await _secrets.DeleteAsync(existing.SecretRef, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gagal menghapus secret untuk profil {ProfileId}: {Error}", id, ex.GetType().Name);
        }

        _logger.LogInformation("Profil backup dihapus. ProfileId={ProfileId}", id);
    }
}

public sealed record TableListResult(bool Success, IReadOnlyList<string> Tables, string Message);

public sealed class ConnectionService
{
    private readonly IMySqlMetadataService _metadata;
    private readonly ISecretStore _secrets;
    private readonly IAppSettingsService _settings;
    private readonly ILogger<ConnectionService> _logger;

    public ConnectionService(
        IMySqlMetadataService metadata,
        ISecretStore secrets,
        IAppSettingsService settings,
        ILogger<ConnectionService> logger)
    {
        _metadata = metadata;
        _secrets = secrets;
        _settings = settings;
        _logger = logger;
    }

    public async Task<ConnectionTestResult> TestConnectionAsync(ProfileDraft draft, CancellationToken ct)
    {
        var (request, error) = await BuildRequestAsync(draft, ct).ConfigureAwait(false);
        if (request is null)
        {
            return new ConnectionTestResult(false, error ?? "Data koneksi belum lengkap.");
        }

        try
        {
            return await _metadata.TestConnectionAsync(request, ct).ConfigureAwait(false);
        }
        catch (ConnectionOperationException ex)
        {
            return new ConnectionTestResult(false, ex.SafeMessage);
        }
        catch (OperationCanceledException)
        {
            return new ConnectionTestResult(false, "Tes koneksi dibatalkan.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Tes koneksi gagal karena kesalahan tak terduga.");
            return new ConnectionTestResult(false, "Tes koneksi gagal karena kesalahan tak terduga. Periksa detail koneksi dan log aplikasi.");
        }
    }

    public async Task<TableListResult> LoadTablesAsync(ProfileDraft draft, CancellationToken ct)
    {
        var (request, error) = await BuildRequestAsync(draft, ct).ConfigureAwait(false);
        if (request is null)
        {
            return new TableListResult(false, [], error ?? "Data koneksi belum lengkap.");
        }

        try
        {
            var tables = await _metadata.LoadBaseTablesAsync(request, ct).ConfigureAwait(false);
            return new TableListResult(true, tables, $"{tables.Count} tabel dasar ditemukan.");
        }
        catch (ConnectionOperationException ex)
        {
            return new TableListResult(false, [], ex.SafeMessage);
        }
        catch (OperationCanceledException)
        {
            return new TableListResult(false, [], "Pemuatan daftar tabel dibatalkan.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Pemuatan daftar tabel gagal karena kesalahan tak terduga.");
            return new TableListResult(false, [], "Gagal memuat daftar tabel karena kesalahan tak terduga.");
        }
    }

    private async Task<(ConnectionRequest? Request, string? Error)> BuildRequestAsync(ProfileDraft draft, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(draft.Host) || string.IsNullOrWhiteSpace(draft.DatabaseName) || string.IsNullOrWhiteSpace(draft.Username))
        {
            return (null, "Host, nama database, dan username wajib diisi sebelum menguji koneksi.");
        }

        if (draft.Port is < 1 or > 65535)
        {
            return (null, "Port harus di antara 1 dan 65535.");
        }

        string? password;
        if (!string.IsNullOrEmpty(draft.NewPassword) && !draft.RemoveStoredPassword)
        {
            password = draft.NewPassword;
        }
        else if (draft.RemoveStoredPassword)
        {
            password = string.Empty;
        }
        else if (draft.ExistingHasPassword && !string.IsNullOrWhiteSpace(draft.ExistingSecretRef))
        {
            try
            {
                password = await _secrets.RetrieveAsync(draft.ExistingSecretRef, ct).ConfigureAwait(false);
            }
            catch (SecretStoreException ex)
            {
                return (null, ex.SafeMessage);
            }

            if (string.IsNullOrEmpty(password))
            {
                return (null, "Password tersimpan tidak ditemukan. Masukkan kembali password pada formulir.");
            }
        }
        else
        {
            // Profil baru tanpa password atau profil tanpa password: koneksi memakai password kosong.
            password = string.Empty;
        }

        var settings = await _settings.GetAsync(ct).ConfigureAwait(false);
        return (new ConnectionRequest
        {
            Host = draft.Host.Trim(),
            Port = draft.Port,
            DatabaseName = draft.DatabaseName.Trim(),
            Username = draft.Username.Trim(),
            Password = password,
            TlsMode = draft.TlsMode,
            TlsCaPath = string.IsNullOrWhiteSpace(draft.TlsCaPath) ? null : draft.TlsCaPath.Trim(),
            ConnectTimeoutSeconds = settings.ConnectTimeoutSeconds
        }, null);
    }
}

public interface IHistoryService
{
    Task<IReadOnlyList<BackupRun>> GetRunsAsync(Guid profileId, int offset, int limit, CancellationToken ct);
    Task<int> CountAsync(Guid profileId, CancellationToken ct);
    Task<BackupRun?> GetLatestAsync(Guid profileId, CancellationToken ct);
    Task<IReadOnlyDictionary<Guid, BackupRun>> GetLatestForProfilesAsync(IEnumerable<Guid> profileIds, CancellationToken ct);
}

public sealed class HistoryService : IHistoryService
{
    private readonly IRunRepository _runs;

    public HistoryService(IRunRepository runs)
    {
        _runs = runs;
    }

    public Task<IReadOnlyList<BackupRun>> GetRunsAsync(Guid profileId, int offset, int limit, CancellationToken ct)
        => _runs.GetRunsAsync(profileId, offset, Math.Clamp(limit, 1, 200), ct);

    public Task<int> CountAsync(Guid profileId, CancellationToken ct) => _runs.CountAsync(profileId, ct);

    public Task<BackupRun?> GetLatestAsync(Guid profileId, CancellationToken ct) => _runs.GetLatestAsync(profileId, ct);

    public Task<IReadOnlyDictionary<Guid, BackupRun>> GetLatestForProfilesAsync(IEnumerable<Guid> profileIds, CancellationToken ct)
        => _runs.GetLatestForProfilesAsync(profileIds, ct);
}

public sealed class RecoveryService
{
    private readonly IRunRepository _runs;
    private readonly IProfileRepository _profiles;
    private readonly IAppSettingsService _settings;
    private readonly ILogger<RecoveryService> _logger;
    private readonly TimeProvider _time;

    public RecoveryService(
        IRunRepository runs,
        IProfileRepository profiles,
        IAppSettingsService settings,
        ILogger<RecoveryService> logger,
        TimeProvider? timeProvider = null)
    {
        _runs = runs;
        _profiles = profiles;
        _settings = settings;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
    }

    public async Task RecoverAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var activeRuns = await _runs.GetActiveRunsAsync(ct).ConfigureAwait(false);
        foreach (var run in activeRuns)
        {
            var reference = run.StartedAtUtc ?? run.CreatedAtUtc;
            run.Status = RunStatus.Failed;
            run.FinishedAtUtc = now;
            run.DurationMs = (long)Math.Max(0, (now - reference).TotalMilliseconds);
            run.ErrorCode = ErrorCodes.AppInterrupted;
            run.SafeErrorMessage = "Aplikasi berhenti saat backup sedang berjalan. Jalankan backup ulang.";
            run.OutputBytes = 0;
            run.OutputPath = null;

            if (!string.IsNullOrWhiteSpace(run.PartialPath))
            {
                TryDelete(run.PartialPath);
                TryDelete(run.PartialPath + ".gz");
            }

            run.PartialPath = null;
            await _runs.UpdateAsync(run, ct).ConfigureAwait(false);
            _logger.LogWarning("Run terputus ditandai gagal. RunId={RunId} ProfileId={ProfileId}", run.Id, run.ProfileId);
        }

        var settings = await _settings.GetAsync(ct).ConfigureAwait(false);
        var cutoff = now.AddHours(-settings.PartialCleanupHours);
        var profiles = await _profiles.GetAllAsync(ct).ConfigureAwait(false);
        foreach (var directory in profiles.Select(p => p.OutputDirectory).Where(d => !string.IsNullOrWhiteSpace(d)).Distinct())
        {
            if (!Directory.Exists(directory))
            {
                continue;
            }

            try
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*.dbup.partial*", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < cutoff)
                        {
                            File.Delete(file);
                            _logger.LogInformation("File sementara lama dibersihkan: {FileName}", Path.GetFileName(file));
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogWarning(ex, "Gagal membersihkan file sementara lama di direktori output.");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Gagal memindai direktori output untuk pembersihan file sementara.");
            }
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Gagal menghapus file sementara run terputus.");
        }
    }
}

public static class ApplicationServiceCollectionExtensions
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IAppSettingsService, SettingsService>();
        services.AddSingleton<IHistoryService, HistoryService>();
        services.AddSingleton<ProfileService>();
        services.AddSingleton<ConnectionService>();
        services.AddSingleton<RecoveryService>();
        services.AddSingleton<BackupUploadQueue>();
        services.AddSingleton<IBackupUploadQueue>(sp => sp.GetRequiredService<BackupUploadQueue>());
        services.AddSingleton<IBackupUploadService>(sp => sp.GetRequiredService<BackupUploadQueue>());
        services.AddSingleton<BackupUploadProcessor>();

        // Pastikan konstruktor konkret dipakai untuk coordinator.
        services.AddSingleton<BackupCoordinator>();
        services.AddSingleton<IBackupCoordinator>(sp => sp.GetRequiredService<BackupCoordinator>());
        return services;
    }
}
