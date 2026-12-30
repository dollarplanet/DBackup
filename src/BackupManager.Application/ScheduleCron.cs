using System.Globalization;
using BackupManager.Domain;

namespace BackupManager.Application;

public static class ScheduleCron
{
    public static bool TryBuild(BackupProfile profile, out string? cron, out string? error)
    {
        cron = null;
        error = null;

        if (profile.ScheduleTime is null)
        {
            error = "Waktu jadwal belum diisi.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(profile.TimeZoneId) || !ProfileValidator.IsValidTimeZone(profile.TimeZoneId))
        {
            error = "Zona waktu jadwal tidak valid.";
            return false;
        }

        var time = profile.ScheduleTime.Value;
        if (profile.ScheduleKind == ScheduleKind.Daily)
        {
            cron = string.Create(CultureInfo.InvariantCulture, $"0 {time.Minute} {time.Hour} * * ?");
            return true;
        }

        if (profile.ScheduleDays.Count == 0)
        {
            error = "Pilih minimal satu hari untuk jadwal mingguan.";
            return false;
        }

        var orderedDays = new[] { DayOfWeek.Sunday, DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday }
            .Where(profile.ScheduleDays.Contains)
            .Select(ToQuartzDay);
        cron = string.Create(CultureInfo.InvariantCulture, $"0 {time.Minute} {time.Hour} ? * {string.Join(",", orderedDays)}");
        return true;
    }

    public static TimeZoneInfo ResolveTimeZone(string timeZoneId)
        => TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);

    /// <summary>
    /// Perkiraan waktu eksekusi berikutnya untuk pratinjau formulir. Scheduler Quartz tetap menjadi acuan utama.
    /// </summary>
    public static DateTimeOffset? GetNextOccurrence(BackupProfile profile, DateTimeOffset afterUtc)
    {
        if (profile.ScheduleTime is null || string.IsNullOrWhiteSpace(profile.TimeZoneId))
        {
            return null;
        }

        try
        {
            var timeZone = TimeZoneInfo.FindSystemTimeZoneById(profile.TimeZoneId);
            var localAfter = TimeZoneInfo.ConvertTime(afterUtc, timeZone);
            var time = profile.ScheduleTime.Value;

            for (var dayOffset = 0; dayOffset <= 8; dayOffset++)
            {
                var localDate = localAfter.Date.AddDays(dayOffset);
                if (profile.ScheduleKind == ScheduleKind.Weekly && !profile.ScheduleDays.Contains(localDate.DayOfWeek))
                {
                    continue;
                }

                var localDateTime = DateTime.SpecifyKind(localDate.Add(time.ToTimeSpan()), DateTimeKind.Unspecified);
                if (timeZone.IsInvalidTime(localDateTime))
                {
                    continue;
                }

                var offset = timeZone.GetUtcOffset(localDateTime);
                var candidate = new DateTimeOffset(localDateTime, offset);
                if (candidate > afterUtc)
                {
                    return candidate.ToUniversalTime();
                }
            }
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
        }

        return null;
    }

    public static string ToQuartzDay(DayOfWeek day) => day switch
    {
        DayOfWeek.Sunday => "SUN",
        DayOfWeek.Monday => "MON",
        DayOfWeek.Tuesday => "TUE",
        DayOfWeek.Wednesday => "WED",
        DayOfWeek.Thursday => "THU",
        DayOfWeek.Friday => "FRI",
        DayOfWeek.Saturday => "SAT",
        _ => throw new ArgumentOutOfRangeException(nameof(day))
    };

    public static string DescribeSchedule(BackupProfile profile)
    {
        if (!profile.ScheduleEnabled || profile.ScheduleTime is null)
        {
            return "Manual";
        }

        var time = profile.ScheduleTime.Value.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (profile.ScheduleKind == ScheduleKind.Daily)
        {
            return $"Harian {time}";
        }

        var dayNames = new Dictionary<DayOfWeek, string>
        {
            [DayOfWeek.Monday] = "Sen",
            [DayOfWeek.Tuesday] = "Sel",
            [DayOfWeek.Wednesday] = "Rab",
            [DayOfWeek.Thursday] = "Kam",
            [DayOfWeek.Friday] = "Jum",
            [DayOfWeek.Saturday] = "Sab",
            [DayOfWeek.Sunday] = "Min"
        };
        var days = new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday }
            .Where(profile.ScheduleDays.Contains)
            .Select(d => dayNames[d]);
        return $"Mingguan {string.Join(", ", days)} {time}";
    }
}
