using BackupManager.Domain;

namespace BackupManager.Application;

public sealed class ProfileDraft
{
    public Guid? Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 3306;
    public string DatabaseName { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string? NewPassword { get; set; }

    /// <summary>Hapus password tersimpan sehingga profil menjadi profil tanpa password.</summary>
    public bool RemoveStoredPassword { get; set; }

    /// <summary>True bila profil tersimpan saat ini memakai password di secret store.</summary>
    public bool ExistingHasPassword { get; set; }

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
    public string? ExistingSecretRef { get; set; }

    public bool IsNew => Id is null;

    public BackupProfile ToProfile(DateTime nowUtc, string secretRef)
    {
        return new BackupProfile
        {
            Id = Id ?? Guid.NewGuid(),
            Name = Name.Trim(),
            Host = Host.Trim(),
            Port = Port,
            DatabaseName = DatabaseName.Trim(),
            Username = Username.Trim(),
            SecretRef = secretRef,
            HasPassword = !RemoveStoredPassword && (!string.IsNullOrEmpty(NewPassword) || ExistingHasPassword),
            TlsMode = TlsMode,
            TlsCaPath = string.IsNullOrWhiteSpace(TlsCaPath) ? null : TlsCaPath.Trim(),
            SelectedTables = SelectedTables.Distinct(StringComparer.Ordinal).ToList(),
            OutputDirectory = OutputDirectory.Trim(),
            FileNamePattern = FileNamePattern.Trim(),
            CompressOutput = CompressOutput,
            AutoUploadEnabled = AutoUploadEnabled,
            ScheduleEnabled = ScheduleEnabled,
            ScheduleKind = ScheduleKind,
            ScheduleTime = ScheduleTime,
            ScheduleDays = ScheduleDays.Distinct().ToList(),
            TimeZoneId = TimeZoneId,
            IsEnabled = IsEnabled,
            CreatedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc
        };
    }

    public static ProfileDraft FromProfile(BackupProfile profile)
    {
        return new ProfileDraft
        {
            Id = profile.Id,
            Name = profile.Name,
            Host = profile.Host,
            Port = profile.Port,
            DatabaseName = profile.DatabaseName,
            Username = profile.Username,
            NewPassword = null,
            RemoveStoredPassword = false,
            ExistingHasPassword = profile.HasPassword,
            TlsMode = profile.TlsMode,
            TlsCaPath = profile.TlsCaPath,
            SelectedTables = new List<string>(profile.SelectedTables),
            OutputDirectory = profile.OutputDirectory,
            FileNamePattern = profile.FileNamePattern,
            CompressOutput = profile.CompressOutput,
            AutoUploadEnabled = profile.AutoUploadEnabled,
            ScheduleEnabled = profile.ScheduleEnabled,
            ScheduleKind = profile.ScheduleKind,
            ScheduleTime = profile.ScheduleTime,
            ScheduleDays = new List<DayOfWeek>(profile.ScheduleDays),
            TimeZoneId = profile.TimeZoneId,
            IsEnabled = profile.IsEnabled,
            ExistingSecretRef = profile.SecretRef
        };
    }
}
