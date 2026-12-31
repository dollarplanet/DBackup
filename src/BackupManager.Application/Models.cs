using BackupManager.Domain;

namespace BackupManager.Application;

public enum BackupPhase
{
    Queued,
    WaitingForSlot,
    Running,
    Finalizing,
    Completed,
    Failed,
    Cancelled
}

public sealed record BackupProgress(
    Guid RunId,
    Guid ProfileId,
    BackupPhase Phase,
    long BytesWritten,
    TimeSpan Elapsed,
    string? OutputPath = null,
    string? ErrorCode = null,
    string? Message = null);

public sealed record ActiveBackupInfo(
    Guid RunId,
    Guid ProfileId,
    BackupPhase Phase,
    long BytesWritten,
    DateTime StartedAtUtc);

public sealed class ConnectionRequest
{
    public required string Host { get; init; }
    public int Port { get; init; } = 3306;
    public required string DatabaseName { get; init; }
    public required string Username { get; init; }
    public required string Password { get; init; }
    public TlsMode TlsMode { get; init; } = TlsMode.Required;
    public string? TlsCaPath { get; init; }
    public int ConnectTimeoutSeconds { get; init; } = 15;

    public override string ToString() => $"ConnectionRequest({Host}:{Port}/{DatabaseName}, user={Username})";
}

public sealed record ConnectionTestResult(bool Success, string Message, string? ServerVersion = null, string? Flavor = null);

public sealed class DumpExecutionRequest
{
    public required string ToolPath { get; init; }
    public required string ToolFlavor { get; init; }
    public required string Host { get; init; }
    public int Port { get; init; }
    public required string DatabaseName { get; init; }
    public required string Username { get; init; }
    public required string Password { get; init; }
    public TlsMode TlsMode { get; init; }
    public string? TlsCaPath { get; init; }
    public required IReadOnlyList<string> Tables { get; init; }
    public required string PartialOutputPath { get; init; }
    public int ConnectTimeoutSeconds { get; init; } = 15;

    public override string ToString()
        => $"DumpExecutionRequest({Host}:{Port}/{DatabaseName}, user={Username}, tables={Tables.Count}, flavor={ToolFlavor})";
}

public sealed record DumpProcessResult(int ExitCode, bool Cancelled, bool DependencyMissing, long DurationMs);

public sealed record DumpToolInfo(
    bool Available,
    string? Path,
    string? Version,
    string Flavor,
    string? ErrorCode,
    string Message);

public sealed record SecretStoreStatus(bool Available, string ProviderName, string Message);

public sealed class DumpToolInfoCache
{
    public DumpToolInfo? Current { get; set; }
}

public sealed class AppSettings
{
    public int GlobalParallelism { get; set; } = 2;
    public string? DumpToolPath { get; set; }
    public int ConnectTimeoutSeconds { get; set; } = 15;
    public int ShutdownTimeoutSeconds { get; set; } = 60;
    public int PartialCleanupHours { get; set; } = 24;
    public string? CloudApiBaseUrl { get; set; }
    public string? CloudInstanceName { get; set; }
    public bool TrayModeEnabled { get; set; }

    public AppSettings Clone() => new()
    {
        GlobalParallelism = GlobalParallelism,
        DumpToolPath = DumpToolPath,
        ConnectTimeoutSeconds = ConnectTimeoutSeconds,
        ShutdownTimeoutSeconds = ShutdownTimeoutSeconds,
        PartialCleanupHours = PartialCleanupHours,
        CloudApiBaseUrl = CloudApiBaseUrl,
        CloudInstanceName = CloudInstanceName,
        TrayModeEnabled = TrayModeEnabled
    };
}
