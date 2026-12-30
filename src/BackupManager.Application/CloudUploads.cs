using BackupManager.Contracts;
using BackupManager.Domain;
using Microsoft.Extensions.Logging;

namespace BackupManager.Application;

public static class CloudUploadSettings
{
    public const string ApiKeySecretRef = "dbackup-cloud-upload-api-key";
    public const int MaxAttempts = 5;

    public static bool TryBuildEndpoint(string? baseUrl, out Uri endpoint, out string? error)
    {
        endpoint = null!;
        error = null;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            error = "URL dasar Web API wajib diisi.";
            return false;
        }

        var text = baseUrl.Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp))
        {
            error = "URL dasar Web API harus berupa URL http atau https yang valid.";
            return false;
        }

        if (baseUri.Scheme == Uri.UriSchemeHttp && !baseUri.IsLoopback)
        {
            error = "URL Web API harus memakai HTTPS, kecuali alamat loopback untuk pengujian lokal.";
            return false;
        }

        if (!string.IsNullOrEmpty(baseUri.UserInfo))
        {
            error = "URL Web API tidak boleh mengandung username atau password.";
            return false;
        }

        if (!string.IsNullOrEmpty(baseUri.Query) || !string.IsNullOrEmpty(baseUri.Fragment))
        {
            error = "URL dasar Web API tidak boleh mengandung query atau fragment.";
            return false;
        }

        var normalized = baseUri.AbsoluteUri.EndsWith('/') ? baseUri : new Uri(baseUri.AbsoluteUri + "/");
        endpoint = new Uri(normalized, UploadProtocol.BackupsPath.TrimStart('/'));
        return true;
    }

    public static List<string> ValidateCloudSettings(AppSettings settings)
    {
        var errors = new List<string>();
        var hasUrl = !string.IsNullOrWhiteSpace(settings.CloudApiBaseUrl);
        var hasInstance = !string.IsNullOrWhiteSpace(settings.CloudInstanceName);
        if (hasUrl && !TryBuildEndpoint(settings.CloudApiBaseUrl, out _, out var urlError))
        {
            errors.Add(urlError!);
        }

        if (hasInstance && !UploadProtocol.TryNormalizeInstanceName(settings.CloudInstanceName, out _))
        {
            errors.Add("Nama instance hanya boleh berisi huruf, angka, dan garis bawah (maksimal 64 karakter).");
        }

        if (hasUrl != hasInstance)
        {
            errors.Add("URL dasar Web API dan nama instance DBackup harus diisi bersama-sama.");
        }

        return errors;
    }

    public static string NormalizeCloudInstanceName(string? value)
        => UploadProtocol.TryNormalizeInstanceName(value, out var normalized) ? normalized : string.Empty;
}

public enum BackupUploadStatus
{
    Pending,
    Uploading,
    Succeeded,
    Failed
}

public sealed class BackupUploadJob
{
    public Guid RunId { get; set; }
    public Guid ProfileId { get; set; }
    public string ProfileName { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public DateTime BackupCreatedAtUtc { get; set; }
    public BackupUploadStatus Status { get; set; } = BackupUploadStatus.Pending;
    public int AttemptCount { get; set; }
    public DateTime? NextAttemptAtUtc { get; set; }
    public DateTime? StartedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public string? LastErrorCode { get; set; }
    public string? SafeErrorMessage { get; set; }
    public string? RemoteFileName { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }

    public string FileName => Path.GetFileName(FilePath);
}

public interface IUploadJobRepository
{
    Task AddAsync(BackupUploadJob job, CancellationToken ct);
    Task<BackupUploadJob?> GetAsync(Guid runId, CancellationToken ct);
    Task<IReadOnlyDictionary<Guid, BackupUploadJob>> GetByRunIdsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct);
    Task<IReadOnlyList<BackupUploadJob>> GetDueAsync(DateTime nowUtc, int limit, CancellationToken ct);
    Task UpdateAsync(BackupUploadJob job, CancellationToken ct);
    Task ResetUploadingAsync(CancellationToken ct);
}

public static class CloudUploadErrorCodes
{
    public const string Configuration = "CLOUD_CONFIGURATION";
    public const string FileMissing = "CLOUD_FILE_MISSING";
    public const string FileUnreadable = "CLOUD_FILE_UNREADABLE";
    public const string AuthenticationFailed = "CLOUD_AUTH_FAILED";
    public const string Rejected = "CLOUD_REJECTED";
    public const string Conflict = "CLOUD_CONFLICT";
    public const string Network = "CLOUD_NETWORK";
    public const string Server = "CLOUD_SERVER";
    public const string Timeout = "CLOUD_TIMEOUT";
    public const string Unexpected = "CLOUD_UNEXPECTED";
}

public enum CloudUploadOutcome
{
    Succeeded,
    AlreadyExisted,
    TransientFailure,
    PermanentFailure
}

public sealed record CloudUploadRequest(
    Guid BackupId,
    Guid ProfileId,
    string ProfileName,
    string FilePath,
    DateTime BackupCreatedAtUtc,
    Uri Endpoint,
    string InstanceName,
    string ApiKey);

public sealed record CloudUploadResult(
    CloudUploadOutcome Outcome,
    string? ErrorCode = null,
    string? SafeMessage = null,
    string? RemoteFileName = null)
{
    public bool IsSuccess => Outcome is CloudUploadOutcome.Succeeded or CloudUploadOutcome.AlreadyExisted;

    public static CloudUploadResult Success(string? remoteFileName = null)
        => new(CloudUploadOutcome.Succeeded, RemoteFileName: remoteFileName);

    public static CloudUploadResult AlreadyExists(string? remoteFileName = null)
        => new(CloudUploadOutcome.AlreadyExisted, RemoteFileName: remoteFileName);

    public static CloudUploadResult Transient(string errorCode, string safeMessage)
        => new(CloudUploadOutcome.TransientFailure, errorCode, safeMessage);

    public static CloudUploadResult Permanent(string errorCode, string safeMessage)
        => new(CloudUploadOutcome.PermanentFailure, errorCode, safeMessage);
}

public interface ICloudUploadClient
{
    Task<CloudUploadResult> UploadAsync(CloudUploadRequest request, CancellationToken ct);
}

public interface IBackupUploadQueue
{
    Task EnqueueForRunAsync(BackupRun run, CancellationToken ct);
}

public interface IBackupUploadService
{
    Task<IReadOnlyDictionary<Guid, BackupUploadJob>> GetForRunsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct);
    Task<bool> RetryAsync(Guid runId, CancellationToken ct);
}

public sealed class BackupUploadQueue : IBackupUploadQueue, IBackupUploadService
{
    private readonly IUploadJobRepository _jobs;
    private readonly IProfileRepository _profiles;
    private readonly TimeProvider _time;
    private readonly ILogger<BackupUploadQueue> _logger;

    public BackupUploadQueue(
        IUploadJobRepository jobs,
        IProfileRepository profiles,
        ILogger<BackupUploadQueue> logger,
        TimeProvider? timeProvider = null)
    {
        _jobs = jobs;
        _profiles = profiles;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
    }

    public async Task EnqueueForRunAsync(BackupRun run, CancellationToken ct)
    {
        if (run.Status != RunStatus.Succeeded || string.IsNullOrWhiteSpace(run.OutputPath))
        {
            return;
        }

        var profile = await _profiles.GetByIdAsync(run.ProfileId, ct).ConfigureAwait(false);
        if (profile is null || !profile.AutoUploadEnabled)
        {
            return;
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var job = new BackupUploadJob
        {
            RunId = run.Id,
            ProfileId = run.ProfileId,
            ProfileName = profile.Name,
            FilePath = run.OutputPath,
            BackupCreatedAtUtc = run.StartedAtUtc ?? run.CreatedAtUtc,
            Status = BackupUploadStatus.Pending,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        await _jobs.AddAsync(job, ct).ConfigureAwait(false);
        _logger.LogInformation("Backup masuk antrean upload. RunId={RunId} ProfileId={ProfileId} FileName={FileName}",
            job.RunId, job.ProfileId, job.FileName);
    }

    public Task<IReadOnlyDictionary<Guid, BackupUploadJob>> GetForRunsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct)
        => _jobs.GetByRunIdsAsync(runIds, ct);

    public async Task<bool> RetryAsync(Guid runId, CancellationToken ct)
    {
        var job = await _jobs.GetAsync(runId, ct).ConfigureAwait(false);
        if (job is null || job.Status != BackupUploadStatus.Failed)
        {
            return false;
        }

        var now = _time.GetUtcNow().UtcDateTime;
        job.Status = BackupUploadStatus.Pending;
        job.AttemptCount = 0;
        job.NextAttemptAtUtc = null;
        job.StartedAtUtc = null;
        job.CompletedAtUtc = null;
        job.LastErrorCode = null;
        job.SafeErrorMessage = null;
        job.UpdatedAtUtc = now;
        await _jobs.UpdateAsync(job, ct).ConfigureAwait(false);
        _logger.LogInformation("Upload backup dijadwalkan ulang secara manual. RunId={RunId}", runId);
        return true;
    }
}

public sealed class BackupUploadProcessor
{
    private readonly IUploadJobRepository _jobs;
    private readonly IAppSettingsService _settings;
    private readonly ISecretStore _secrets;
    private readonly ICloudUploadClient _client;
    private readonly TimeProvider _time;
    private readonly ILogger<BackupUploadProcessor> _logger;

    public BackupUploadProcessor(
        IUploadJobRepository jobs,
        IAppSettingsService settings,
        ISecretStore secrets,
        ICloudUploadClient client,
        ILogger<BackupUploadProcessor> logger,
        TimeProvider? timeProvider = null)
    {
        _jobs = jobs;
        _settings = settings;
        _secrets = secrets;
        _client = client;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
    }

    public async Task<int> ProcessDueAsync(CancellationToken ct)
    {
        var settings = await _settings.GetAsync(ct).ConfigureAwait(false);
        var now = _time.GetUtcNow().UtcDateTime;
        var due = await _jobs.GetDueAsync(now, 10, ct).ConfigureAwait(false);
        if (due.Count == 0)
        {
            return 0;
        }

        Uri? endpoint = null;
        var configurationError = BuildConfigurationError(settings, out endpoint);
        string? apiKey = null;
        if (configurationError is null)
        {
            try
            {
                apiKey = await _secrets.RetrieveAsync(CloudUploadSettings.ApiKeySecretRef, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(apiKey))
                {
                    configurationError = "API key upload belum disimpan di pengaturan.";
                }
            }
            catch (SecretStoreException ex)
            {
                configurationError = ex.SafeMessage;
            }
        }

        if (configurationError is not null)
        {
            foreach (var job in due)
            {
                await FailAsync(job, CloudUploadErrorCodes.Configuration,
                    $"Konfigurasi upload belum lengkap: {configurationError} Perbaiki pengaturan lalu coba ulang.",
                    CancellationToken.None).ConfigureAwait(false);
            }

            return due.Count;
        }

        var instance = CloudUploadSettings.NormalizeCloudInstanceName(settings.CloudInstanceName);
        foreach (var job in due)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(job.FilePath))
            {
                await FailAsync(job, CloudUploadErrorCodes.FileMissing,
                    "File backup tidak ditemukan di folder output. Upload tidak dapat dilakukan.",
                    CancellationToken.None).ConfigureAwait(false);
                continue;
            }

            await ProcessJobAsync(job, endpoint!, instance, apiKey!, ct).ConfigureAwait(false);
        }

        return due.Count;
    }

    private async Task ProcessJobAsync(
        BackupUploadJob job,
        Uri endpoint,
        string instance,
        string apiKey,
        CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        job.Status = BackupUploadStatus.Uploading;
        job.StartedAtUtc = now;
        job.UpdatedAtUtc = now;
        await _jobs.UpdateAsync(job, CancellationToken.None).ConfigureAwait(false);

        CloudUploadResult result;
        try
        {
            result = await _client.UploadAsync(new CloudUploadRequest(
                job.RunId,
                job.ProfileId,
                job.ProfileName,
                job.FilePath,
                job.BackupCreatedAtUtc,
                endpoint,
                instance,
                apiKey), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            job.Status = BackupUploadStatus.Pending;
            job.StartedAtUtc = null;
            job.NextAttemptAtUtc = now;
            job.UpdatedAtUtc = _time.GetUtcNow().UtcDateTime;
            await _jobs.UpdateAsync(job, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Client upload menghasilkan kesalahan tak terduga. RunId={RunId}", job.RunId);
            result = CloudUploadResult.Transient(
                CloudUploadErrorCodes.Unexpected,
                "Upload gagal karena kesalahan tak terduga. Akan dicoba ulang.");
        }

        var finishedAt = _time.GetUtcNow().UtcDateTime;
        job.UpdatedAtUtc = finishedAt;
        if (result.IsSuccess)
        {
            job.Status = BackupUploadStatus.Succeeded;
            job.CompletedAtUtc = finishedAt;
            job.NextAttemptAtUtc = null;
            job.LastErrorCode = null;
            job.SafeErrorMessage = null;
            job.RemoteFileName = result.RemoteFileName ?? job.FileName;
            await _jobs.UpdateAsync(job, CancellationToken.None).ConfigureAwait(false);
            _logger.LogInformation("Upload backup berhasil. RunId={RunId} Instance={Instance} RemoteFileName={RemoteFileName} Outcome={Outcome}",
                job.RunId, instance, job.RemoteFileName, result.Outcome);
            return;
        }

        if (result.Outcome == CloudUploadOutcome.PermanentFailure || job.AttemptCount + 1 >= CloudUploadSettings.MaxAttempts)
        {
            await FailAsync(job, result.ErrorCode ?? CloudUploadErrorCodes.Unexpected,
                result.SafeMessage ?? "Upload backup gagal.", CancellationToken.None).ConfigureAwait(false);
            return;
        }

        job.AttemptCount++;
        job.Status = BackupUploadStatus.Pending;
        job.StartedAtUtc = null;
        job.CompletedAtUtc = null;
        job.NextAttemptAtUtc = finishedAt + Backoff(job.AttemptCount);
        job.LastErrorCode = result.ErrorCode ?? CloudUploadErrorCodes.Network;
        job.SafeErrorMessage = result.SafeMessage ?? "Upload backup gagal sementara dan akan dicoba ulang.";
        await _jobs.UpdateAsync(job, CancellationToken.None).ConfigureAwait(false);
        _logger.LogWarning(
            "Upload backup gagal sementara. RunId={RunId} Attempt={Attempt} NextAttemptAtUtc={NextAttemptAtUtc} ErrorCode={ErrorCode}",
            job.RunId, job.AttemptCount, job.NextAttemptAtUtc, job.LastErrorCode);
    }

    private async Task FailAsync(BackupUploadJob job, string errorCode, string safeMessage, CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        job.Status = BackupUploadStatus.Failed;
        job.AttemptCount++;
        job.StartedAtUtc = job.StartedAtUtc ?? now;
        job.CompletedAtUtc = now;
        job.NextAttemptAtUtc = null;
        job.LastErrorCode = errorCode;
        job.SafeErrorMessage = safeMessage;
        job.UpdatedAtUtc = now;
        await _jobs.UpdateAsync(job, ct).ConfigureAwait(false);
        _logger.LogWarning("Upload backup gagal. RunId={RunId} ErrorCode={ErrorCode}", job.RunId, errorCode);
    }

    private static string? BuildConfigurationError(AppSettings settings, out Uri? endpoint)
    {
        endpoint = null;
        var errors = CloudUploadSettings.ValidateCloudSettings(settings);
        if (errors.Count > 0)
        {
            return string.Join(" ", errors);
        }

        if (!CloudUploadSettings.TryBuildEndpoint(settings.CloudApiBaseUrl, out var built, out var urlError))
        {
            return urlError ?? "Konfigurasi upload tidak valid.";
        }

        endpoint = built;
        return null;
    }

    private static TimeSpan Backoff(int attempt)
        => TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(2, Math.Max(0, attempt - 1))));
}
