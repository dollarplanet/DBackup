namespace BackupManager.Domain;

public sealed class BackupProfile
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 3306;
    public string DatabaseName { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string SecretRef { get; set; } = string.Empty;
    public bool HasPassword { get; set; } = true;
    public TlsMode TlsMode { get; set; } = TlsMode.Required;
    public string? TlsCaPath { get; set; }
    public List<string> SelectedTables { get; set; } = new();
    public string OutputDirectory { get; set; } = string.Empty;
    public string FileNamePattern { get; set; } = global::BackupManager.Domain.FileNamePattern.DefaultPattern;
    public bool CompressOutput { get; set; }
    public bool AutoUploadEnabled { get; set; }
    public bool ScheduleEnabled { get; set; }
    public ScheduleKind ScheduleKind { get; set; } = ScheduleKind.Daily;
    public TimeOnly? ScheduleTime { get; set; }
    public List<DayOfWeek> ScheduleDays { get; set; } = new();
    public string TimeZoneId { get; set; } = TimeZoneInfo.Local.Id;
    public bool IsEnabled { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public DateTime? LastRunAtUtc { get; set; }

    public string DisplayServer => $"{Host}:{Port}/{DatabaseName}";

    public BackupProfile Clone() => new()
    {
        Id = Id,
        Name = Name,
        Host = Host,
        Port = Port,
        DatabaseName = DatabaseName,
        Username = Username,
        SecretRef = SecretRef,
        HasPassword = HasPassword,
        TlsMode = TlsMode,
        TlsCaPath = TlsCaPath,
        SelectedTables = new List<string>(SelectedTables),
        OutputDirectory = OutputDirectory,
        FileNamePattern = FileNamePattern,
        CompressOutput = CompressOutput,
        AutoUploadEnabled = AutoUploadEnabled,
        ScheduleEnabled = ScheduleEnabled,
        ScheduleKind = ScheduleKind,
        ScheduleTime = ScheduleTime,
        ScheduleDays = new List<DayOfWeek>(ScheduleDays),
        TimeZoneId = TimeZoneId,
        IsEnabled = IsEnabled,
        CreatedAtUtc = CreatedAtUtc,
        UpdatedAtUtc = UpdatedAtUtc,
        LastRunAtUtc = LastRunAtUtc
    };
}
