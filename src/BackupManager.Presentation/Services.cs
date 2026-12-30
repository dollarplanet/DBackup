using System.Globalization;
using Avalonia.Media;
using BackupManager.Application;
using BackupManager.Domain;

namespace BackupManager.Presentation;

public interface IUiDispatcher
{
    void Post(Action action);
}

public interface IPlatformDialogService
{
    Task<string?> PickFolderAsync(string? startPath);
    Task<string?> PickFileAsync(string title, string? startPath, bool executableOnly);
    Task OpenFolderAsync(string? fileOrFolderPath);
    Task CopyTextAsync(string text);
}

public interface INavigationService
{
    Task ShowDashboardAsync();
    Task OpenProfileFormAsync(Guid? profileId);
    Task OpenHistoryAsync(Guid profileId);
    Task ShowSettingsAsync();
}

public static class UiFormat
{
    public static readonly IBrush SuccessBrush = new SolidColorBrush(Color.Parse("#16A34A"));
    public static readonly IBrush DangerBrush = new SolidColorBrush(Color.Parse("#DC2626"));
    public static readonly IBrush WarningBrush = new SolidColorBrush(Color.Parse("#D97706"));
    public static readonly IBrush InfoBrush = new SolidColorBrush(Color.Parse("#2563EB"));
    public static readonly IBrush NeutralBrush = new SolidColorBrush(Color.Parse("#6B7280"));

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        double value = bytes;
        string[] units = ["KB", "MB", "GB", "TB"];
        var index = -1;
        do
        {
            value /= 1024;
            index++;
        } while (value >= 1024 && index < units.Length - 1);

        return string.Create(CultureInfo.InvariantCulture, $"{value:0.##} {units[index]}");
    }

    public static string FormatDuration(long? milliseconds)
    {
        if (milliseconds is null)
        {
            return "–";
        }

        var span = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds.Value));
        if (span.TotalHours >= 1)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalHours}j {span.Minutes}m {span.Seconds}d");
        }

        if (span.TotalMinutes >= 1)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{span.Minutes}m {span.Seconds}d");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{span.TotalSeconds:0.0} dtk");
    }

    public static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed.TotalHours >= 1)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{elapsed.Minutes:00}:{elapsed.Seconds:00}");
    }

    public static string FormatLocal(DateTime? utc)
    {
        if (utc is null)
        {
            return "–";
        }

        var local = utc.Value.ToUniversalTime().ToLocalTime();
        return local.ToString("dd MMM yyyy HH:mm", CultureInfo.InvariantCulture);
    }

    public static string StatusText(RunStatus? status) => status switch
    {
        RunStatus.Queued => "Menunggu",
        RunStatus.Running => "Berjalan",
        RunStatus.Succeeded => "Sukses",
        RunStatus.Failed => "Gagal",
        RunStatus.Cancelled => "Dibatalkan",
        _ => "Belum ada"
    };

    public static IBrush StatusBrush(RunStatus? status) => status switch
    {
        RunStatus.Queued => WarningBrush,
        RunStatus.Running => InfoBrush,
        RunStatus.Succeeded => SuccessBrush,
        RunStatus.Failed => DangerBrush,
        RunStatus.Cancelled => NeutralBrush,
        _ => NeutralBrush
    };

    public static string PhaseText(BackupPhase phase) => phase switch
    {
        BackupPhase.Queued => "Dalam antrean",
        BackupPhase.WaitingForSlot => "Menunggu slot paralel",
        BackupPhase.Running => "Berjalan",
        BackupPhase.Finalizing => "Menyelesaikan file",
        BackupPhase.Completed => "Sukses",
        BackupPhase.Failed => "Gagal",
        BackupPhase.Cancelled => "Dibatalkan",
        _ => "–"
    };

    public static string TriggerText(TriggerType trigger) => trigger == TriggerType.Scheduled ? "Terjadwal" : "Manual";

    public static string DescribeSchedule(BackupProfile profile)
    {
        var text = ScheduleCron.DescribeSchedule(profile);
        if (!profile.IsEnabled && profile.ScheduleEnabled)
        {
            return $"{text} (profil nonaktif)";
        }

        return text;
    }

    public static string DescribeNextRun(DateTimeOffset? nextRun, BackupProfile profile)
    {
        if (!profile.IsEnabled)
        {
            return "–";
        }

        if (!profile.ScheduleEnabled)
        {
            return "–";
        }

        if (nextRun is null)
        {
            return "–";
        }

        var local = nextRun.Value.ToLocalTime();
        return local.ToString("dd MMM yyyy HH:mm", CultureInfo.InvariantCulture);
    }
}

public sealed class ChoiceOption
{
    public ChoiceOption(string value, string label)
    {
        Value = value;
        Label = label;
    }

    public string Value { get; }
    public string Label { get; }

    public override string ToString() => Label;
}
