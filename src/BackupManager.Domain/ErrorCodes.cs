namespace BackupManager.Domain;

public static class ErrorCodes
{
    public const string ProfileNotFound = "PROFILE_NOT_FOUND";
    public const string ProfileDisabled = "PROFILE_DISABLED";
    public const string BackupAlreadyRunning = "BACKUP_ALREADY_RUNNING";
    public const string NoTablesSelected = "NO_TABLES_SELECTED";
    public const string SecretMissing = "SECRET_MISSING";
    public const string SecretStoreUnavailable = "SECRET_STORE_UNAVAILABLE";
    public const string TableUnavailable = "TABLE_UNAVAILABLE";
    public const string OutputNotWritable = "OUTPUT_NOT_WRITABLE";
    public const string ToolNotFound = "TOOL_NOT_FOUND";
    public const string ToolInvalid = "TOOL_INVALID";
    public const string ToolDependencyMissing = "TOOL_DEPENDENCY_MISSING";
    public const string DatabaseUnreachable = "DATABASE_UNREACHABLE";
    public const string DumpFailed = "DUMP_FAILED";
    public const string DumpEmptyOutput = "DUMP_EMPTY_OUTPUT";
    public const string CompressionFailed = "COMPRESSION_FAILED";
    public const string OutputExists = "OUTPUT_EXISTS";
    public const string Cancelled = "CANCELLED";
    public const string AppInterrupted = "APP_INTERRUPTED";
    public const string Unknown = "UNKNOWN";

    public static string SafeMessageOrDefault(string? message, string fallback = "Terjadi kesalahan saat menjalankan backup.")
        => string.IsNullOrWhiteSpace(message) ? fallback : message;
}
