using BackupManager.Domain;

namespace BackupManager.Application;

public interface IAppPaths
{
    string AppDataDirectory { get; }
    string DatabasePath { get; }
    string LogsDirectory { get; }
}

public interface IProfileRepository
{
    Task<IReadOnlyList<BackupProfile>> GetAllAsync(CancellationToken ct);
    Task<BackupProfile?> GetByIdAsync(Guid id, CancellationToken ct);
    Task AddAsync(BackupProfile profile, CancellationToken ct);
    Task UpdateAsync(BackupProfile profile, CancellationToken ct);
    Task DeleteAsync(Guid id, CancellationToken ct);
    Task<bool> ExistsNameAsync(string name, Guid? excludeId, CancellationToken ct);
    Task UpdateLastRunAsync(Guid id, DateTime lastRunAtUtc, CancellationToken ct);
}

public interface IRunRepository
{
    Task AddAsync(BackupRun run, CancellationToken ct);
    Task UpdateAsync(BackupRun run, CancellationToken ct);
    Task<BackupRun?> GetByIdAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<BackupRun>> GetActiveRunsAsync(CancellationToken ct);
    Task<IReadOnlyList<BackupRun>> GetRunsAsync(Guid profileId, int offset, int limit, CancellationToken ct);
    Task<BackupRun?> GetLatestAsync(Guid profileId, CancellationToken ct);
    Task<IReadOnlyDictionary<Guid, BackupRun>> GetLatestForProfilesAsync(IEnumerable<Guid> profileIds, CancellationToken ct);
    Task<int> CountAsync(Guid profileId, CancellationToken ct);
}

public interface IAppSettingsRepository
{
    Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken ct);
    Task SetAsync(string key, string value, CancellationToken ct);
}

public interface ISecretStore
{
    Task<SecretStoreStatus> GetStatusAsync(CancellationToken ct);
    Task StoreAsync(string secretRef, string secret, CancellationToken ct);
    Task<string?> RetrieveAsync(string secretRef, CancellationToken ct);
    Task DeleteAsync(string secretRef, CancellationToken ct);
}

public interface IAutoStartService
{
    bool IsSupported { get; }
    string? UnsupportedReason { get; }
    Task<bool> IsEnabledAsync(CancellationToken ct);
    Task SetEnabledAsync(bool enabled, CancellationToken ct);
}

public sealed class AutoStartException : Exception
{
    public AutoStartException(string safeMessage, Exception? inner = null)
        : base(safeMessage, inner)
    {
        SafeMessage = safeMessage;
    }

    public string SafeMessage { get; }
}

public sealed class SecretStoreException : Exception
{
    public SecretStoreException(string errorCode, string safeMessage, Exception? inner = null)
        : base(safeMessage, inner)
    {
        ErrorCode = errorCode;
        SafeMessage = safeMessage;
    }

    public string ErrorCode { get; }
    public string SafeMessage { get; }
}

public sealed class ConnectionOperationException : Exception
{
    public ConnectionOperationException(string errorCode, string safeMessage, Exception? inner = null)
        : base(safeMessage, inner)
    {
        ErrorCode = errorCode;
        SafeMessage = safeMessage;
    }

    public string ErrorCode { get; }
    public string SafeMessage { get; }
}

public interface IMySqlMetadataService
{
    Task<ConnectionTestResult> TestConnectionAsync(ConnectionRequest request, CancellationToken ct);
    Task<IReadOnlyList<string>> LoadBaseTablesAsync(ConnectionRequest request, CancellationToken ct);
    Task<IReadOnlyList<string>> FindMissingTablesAsync(ConnectionRequest request, IReadOnlyCollection<string> tables, CancellationToken ct);
}

public interface IDumpToolService
{
    Task<DumpToolInfo> ResolveAsync(CancellationToken ct);
    Task<DumpToolInfo> ValidatePathAsync(string path, CancellationToken ct);
    string GetBundledToolsDirectory();
}

public interface IDumpRunner
{
    Task<DumpProcessResult> RunAsync(DumpExecutionRequest request, CancellationToken ct);
}

public interface IBackupScheduler
{
    bool IsStarted { get; }
    int ScheduledJobCount { get; }
    Task StartAsync(CancellationToken ct);
    Task StopAsync(CancellationToken ct);
    Task RescheduleAsync(BackupProfile profile, CancellationToken ct);
    Task RemoveAsync(Guid profileId, CancellationToken ct);
    Task<DateTimeOffset?> GetNextRunAsync(Guid profileId, CancellationToken ct);
}

public interface IBackupCoordinator
{
    event EventHandler<BackupProgress>? ProgressChanged;
    bool HasActiveRuns { get; }
    int ActiveCount { get; }
    IReadOnlyList<ActiveBackupInfo> GetActive();
    Task<BackupRun> RunAsync(Guid profileId, TriggerType trigger, CancellationToken ct = default);
    Task CancelAsync(Guid runId, CancellationToken ct = default);
    int CancelAll();
}

public sealed class BackupOperationException : Exception
{
    public BackupOperationException(string errorCode, string safeMessage, Exception? inner = null)
        : base(safeMessage, inner)
    {
        ErrorCode = errorCode;
        SafeMessage = safeMessage;
    }

    public string ErrorCode { get; }
    public string SafeMessage { get; }
}
