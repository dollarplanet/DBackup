using BackupManager.Application;
using BackupManager.Domain;
using BackupManager.Infrastructure.Dumps;
using Xunit;

namespace BackupManager.UnitTests;

public class FileNamePatternTests
{
    [Fact]
    public void Render_ReplacesAllTokens()
    {
        var ts = new DateTime(2026, 12, 29, 10, 30, 0, DateTimeKind.Utc);
        var id = Guid.Parse("a13f0000-0000-0000-0000-000000000000");

        var result = FileNamePattern.Render("{profile}_{database}_{timestamp}_{id}.sql", "Billing Harian", "db-1", ts, id);

        Assert.Equal("Billing_Harian_db-1_20261229T103000Z_a13f.sql", result);
    }

    [Fact]
    public void Render_ReplacesDatetimeWithLocalComputerTime()
    {
        var local = new DateTime(2026, 12, 29, 10, 30, 0, DateTimeKind.Local);
        var id = Guid.Parse("a13f0000-0000-0000-0000-000000000000");

        var result = FileNamePattern.Render("{profile}_{datetime}_{timestamp}_{id}.sql", "Billing Harian", "db-1", local, id);

        var expectedTimestamp = local.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal($"Billing_Harian_20261229_1030_{expectedTimestamp}_a13f.sql", result);
    }

    [Fact]
    public void Validate_AcceptsDatetimeToken()
    {
        FileNamePattern.Validate("{profile}_{datetime}_{id}.sql", out var error);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("backup.sqlx")]
    [InlineData("dir/backup.sql")]
    [InlineData("{unknown}.sql")]
    [InlineData("backup_{profile.sql")]
    [InlineData("backup}.sql")]
    public void Validate_RejectsInvalidPatterns(string pattern)
    {
        FileNamePattern.Validate(pattern, out var error);
        Assert.NotNull(error);
    }

    [Fact]
    public void Validate_AcceptsDefaultPattern()
    {
        FileNamePattern.Validate(FileNamePattern.DefaultPattern, out var error);
        Assert.Null(error);
    }

    [Fact]
    public void Sanitize_ReplacesUnsafeCharacters()
    {
        Assert.Equal("a_b_c", FileNamePattern.Sanitize("a/b:c"));
        Assert.Equal("profile", FileNamePattern.Sanitize("   "));
    }

    [Fact]
    public void ApplyCompression_AddsGzipExtensionOnlyWhenEnabled()
    {
        Assert.Equal("backup.sql", FileNamePattern.ApplyCompression("backup.sql", false));
        Assert.Equal("backup.sql.gz", FileNamePattern.ApplyCompression("backup.sql", true));
    }
}

public class ProfileDraftTests
{
    [Fact]
    public void FromProfile_AndToProfile_RoundTripsCompressOutput()
    {
        var profile = new BackupProfile
        {
            Id = Guid.NewGuid(),
            Name = "Billing",
            Host = "db.local",
            DatabaseName = "billing",
            Username = "backup",
            OutputDirectory = Path.Combine(Path.GetTempPath(), "backup"),
            CompressOutput = true
        };

        var draft = ProfileDraft.FromProfile(profile);
        Assert.True(draft.CompressOutput);

        var roundTripped = draft.ToProfile(DateTime.UtcNow, "ref");
        Assert.True(roundTripped.CompressOutput);

        draft.CompressOutput = false;
        Assert.False(draft.ToProfile(DateTime.UtcNow, "ref").CompressOutput);
    }
}

public class ProfileValidatorTests
{
    private static BackupProfile ValidProfile() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Billing",
        Host = "db.local",
        Port = 3306,
        DatabaseName = "billing",
        Username = "backup",
        SecretRef = "ref",
        OutputDirectory = Path.Combine(Path.GetTempPath(), "backup"),
        FileNamePattern = FileNamePattern.DefaultPattern,
        SelectedTables = ["users"],
        IsEnabled = true,
        ScheduleEnabled = false,
        TimeZoneId = "UTC"
    };

    [Fact]
    public void Validate_ValidProfile_NoErrors()
    {
        var errors = ProfileValidator.Validate(ValidProfile(), hasNewPassword: true, hasStoredSecret: false);
        Assert.Empty(errors);
    }

    [Fact]
    public void Validate_EnabledWithoutTables_ReturnsError()
    {
        var profile = ValidProfile();
        profile.SelectedTables.Clear();
        var errors = ProfileValidator.Validate(profile, true, false);
        Assert.Contains(errors, e => e.Contains("tabel", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Validate_NewProfileWithoutPassword_IsAllowed()
    {
        var profile = ValidProfile();
        profile.HasPassword = false;
        var errors = ProfileValidator.Validate(profile, hasNewPassword: false, hasStoredSecret: false);
        Assert.Empty(errors);
    }

    [Fact]
    public void Validate_ProfileWithPasswordFlagButMissingSecret_ReturnsError()
    {
        var profile = ValidProfile();
        profile.HasPassword = true;
        var errors = ProfileValidator.Validate(profile, hasNewPassword: false, hasStoredSecret: false);
        Assert.Contains(errors, e => e.Contains("Password tersimpan", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_WeeklyScheduleWithoutDays_ReturnsError()
    {
        var profile = ValidProfile();
        profile.ScheduleEnabled = true;
        profile.ScheduleKind = ScheduleKind.Weekly;
        profile.ScheduleTime = new TimeOnly(3, 0);
        profile.ScheduleDays.Clear();
        var errors = ProfileValidator.Validate(profile, true, false);
        Assert.Contains(errors, e => e.Contains("hari", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Validate_InvalidTimeZone_ReturnsError()
    {
        var profile = ValidProfile();
        profile.ScheduleEnabled = true;
        profile.ScheduleTime = new TimeOnly(3, 0);
        profile.TimeZoneId = "Zona/Tidak-Ada";
        var errors = ProfileValidator.Validate(profile, true, false);
        Assert.Contains(errors, e => e.Contains("Zona waktu", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_RelativeOutputDirectory_ReturnsError()
    {
        var profile = ValidProfile();
        profile.OutputDirectory = "relative/path";
        var errors = ProfileValidator.Validate(profile, true, false);
        Assert.Contains(errors, e => e.Contains("absolut", StringComparison.OrdinalIgnoreCase));
    }
}

public class RunStateMachineTests
{
    [Theory]
    [InlineData(RunStatus.Queued, RunStatus.Running, true)]
    [InlineData(RunStatus.Queued, RunStatus.Cancelled, true)]
    [InlineData(RunStatus.Queued, RunStatus.Succeeded, false)]
    [InlineData(RunStatus.Running, RunStatus.Succeeded, true)]
    [InlineData(RunStatus.Running, RunStatus.Failed, true)]
    [InlineData(RunStatus.Running, RunStatus.Cancelled, true)]
    [InlineData(RunStatus.Succeeded, RunStatus.Running, false)]
    [InlineData(RunStatus.Cancelled, RunStatus.Failed, false)]
    public void CanTransition_MatchesStateDiagram(RunStatus from, RunStatus to, bool expected)
    {
        Assert.Equal(expected, RunStateMachine.CanTransition(from, to));
    }

    [Fact]
    public void Transition_Invalid_Throws()
    {
        var run = new BackupRun { Status = RunStatus.Succeeded };
        Assert.Throws<InvalidOperationException>(() => RunStateMachine.Transition(run, RunStatus.Running));
    }
}

public class LogRedactorTests
{
    [Fact]
    public void Sanitize_RemovesPasswordUsernameHostAndConnectionStrings()
    {
        var text = "Access denied for user 'backup'@'db.local' password=supersecret;Server=db.local;Uid=backup;Pwd=supersecret; connect to https://backup:supersecret@db.local/x";

        var result = LogRedactor.Sanitize(text, ["supersecret", "backup", "db.local"]);

        Assert.DoesNotContain("supersecret", result);
        Assert.DoesNotContain("db.local", result);
        Assert.DoesNotContain("backup", result);
    }

    [Fact]
    public void Sanitize_TruncatesLongText()
    {
        var result = LogRedactor.Sanitize(new string('a', 5000), [], maxLength: 100);
        Assert.EndsWith("[dipotong]", result);
        Assert.True(result.Length < 200);
    }

    [Fact]
    public void Sanitize_EmptyReturnsEmpty()
    {
        Assert.Equal(string.Empty, LogRedactor.Sanitize(null, ["x"]));
    }
}

public class ScheduleCronTests
{
    private static BackupProfile Profile(ScheduleKind kind, TimeOnly time, params DayOfWeek[] days) => new()
    {
        ScheduleEnabled = true,
        ScheduleKind = kind,
        ScheduleTime = time,
        ScheduleDays = days.ToList(),
        TimeZoneId = "Asia/Jakarta"
    };

    [Fact]
    public void TryBuild_Daily_BuildsCron()
    {
        Assert.True(ScheduleCron.TryBuild(Profile(ScheduleKind.Daily, new TimeOnly(2, 5)), out var cron, out var error));
        Assert.Null(error);
        Assert.Equal("0 5 2 * * ?", cron);
    }

    [Fact]
    public void TryBuild_Weekly_OrdersDaysFromSunday()
    {
        var profile = Profile(ScheduleKind.Weekly, new TimeOnly(23, 30), DayOfWeek.Friday, DayOfWeek.Monday);
        Assert.True(ScheduleCron.TryBuild(profile, out var cron, out _));
        Assert.Equal("0 30 23 ? * MON,FRI", cron);
    }

    [Fact]
    public void TryBuild_WeeklyWithoutDays_Fails()
    {
        Assert.False(ScheduleCron.TryBuild(Profile(ScheduleKind.Weekly, new TimeOnly(1, 0)), out _, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void GetNextOccurrence_Daily_RespectsTimeZone()
    {
        var profile = Profile(ScheduleKind.Daily, new TimeOnly(9, 0));
        var afterUtc = new DateTimeOffset(2026, 12, 29, 1, 0, 0, TimeSpan.Zero); // 08:00 WIB
        var next = ScheduleCron.GetNextOccurrence(profile, afterUtc);
        Assert.Equal(new DateTimeOffset(2026, 12, 29, 2, 0, 0, TimeSpan.Zero), next);
    }

    [Fact]
    public void GetNextOccurrence_Weekly_SkipsUnselectedDays()
    {
        var profile = Profile(ScheduleKind.Weekly, new TimeOnly(9, 0), DayOfWeek.Wednesday);
        var afterUtc = new DateTimeOffset(2026, 12, 29, 3, 0, 0, TimeSpan.Zero); // Selasa 10:00 WIB
        var next = ScheduleCron.GetNextOccurrence(profile, afterUtc);
        // 30 Dec 2026 09:00 WIB = 02:00 UTC
        Assert.Equal(new DateTimeOffset(2026, 12, 30, 2, 0, 0, TimeSpan.Zero), next);
    }

    [Fact]
    public void DescribeSchedule_FormatsIndonesianText()
    {
        var daily = Profile(ScheduleKind.Daily, new TimeOnly(4, 15));
        Assert.Equal("Harian 04:15", ScheduleCron.DescribeSchedule(daily));
        var weekly = Profile(ScheduleKind.Weekly, new TimeOnly(1, 0), DayOfWeek.Monday, DayOfWeek.Sunday);
        Assert.Equal("Mingguan Sen, Min 01:00", ScheduleCron.DescribeSchedule(weekly));
    }
}

public class DumpArgumentBuilderTests
{
    private static DumpExecutionRequest Request(string flavor = "MySQL", TlsMode tls = TlsMode.Required, string? ca = null)
        => new()
        {
            ToolPath = "/usr/bin/mysqldump",
            ToolFlavor = flavor,
            Host = "db.local",
            Port = 3307,
            DatabaseName = "billing",
            Username = "backup",
            Password = "p@ss \"word\"\\x",
            TlsMode = tls,
            TlsCaPath = ca,
            Tables = ["users", "orders"],
            PartialOutputPath = "/out/billing.sql.dbup.partial",
            ConnectTimeoutSeconds = 15
        };

    [Fact]
    public void Build_MySql_ContainsExpectedOptionsAndNeverPassword()
    {
        var args = DumpArgumentBuilder.Build(Request(), "/tmp/client.cnf");

        Assert.Equal("--defaults-extra-file=/tmp/client.cnf", args[0]);
        Assert.Contains("--protocol=TCP", args);
        Assert.Contains("--host=db.local", args);
        Assert.Contains("--port=3307", args);
        Assert.Contains("--user=backup", args);
        Assert.Contains("--single-transaction", args);
        Assert.Contains("--skip-lock-tables", args);
        Assert.Contains("--hex-blob", args);
        Assert.Contains("--default-character-set=utf8mb4", args);
        Assert.Contains("--no-tablespaces", args);
        Assert.Contains("--triggers", args);
        Assert.Contains("--skip-routines", args);
        Assert.Contains("--skip-events", args);
        Assert.Contains("--column-statistics=0", args);
        Assert.Contains("--set-gtid-purged=OFF", args);
        Assert.Contains("--ssl-mode=REQUIRED", args);
        Assert.DoesNotContain(args, a => a.StartsWith("--connect-timeout", StringComparison.Ordinal));
        Assert.Contains("--result-file=/out/billing.sql.dbup.partial", args);
        Assert.DoesNotContain(args, a => a.Contains("p@ss", StringComparison.Ordinal));
        Assert.DoesNotContain(args, a => a.Equals("--password", StringComparison.Ordinal));

        var separator = args.IndexOf("--");
        Assert.True(separator > 0);
        Assert.Equal(["billing", "users", "orders"], args.Skip(separator + 1).ToArray());
    }

    [Fact]
    public void Build_MySqlWithCa_UsesVerifyCa()
    {
        var args = DumpArgumentBuilder.Build(Request(tls: TlsMode.Required, ca: "/etc/ca.pem"), "/tmp/client.cnf");
        Assert.Contains("--ssl-mode=VERIFY_CA", args);
        Assert.Contains("--ssl-ca=/etc/ca.pem", args);
    }

    [Fact]
    public void Build_MySqlDisabled_UsesSslModeDisabled()
    {
        var args = DumpArgumentBuilder.Build(Request(tls: TlsMode.Disabled), "/tmp/client.cnf");
        Assert.Contains("--ssl-mode=DISABLED", args);
    }

    [Fact]
    public void Build_MariaDb_UsesMariaDbTlsFlagsAndNoMySqlOnlyFlags()
    {
        var args = DumpArgumentBuilder.Build(Request(flavor: "MariaDB", tls: TlsMode.Required), "/tmp/client.cnf");
        Assert.Contains("--ssl", args);
        Assert.Contains("--ssl-verify-server-cert", args);
        Assert.DoesNotContain("--ssl-mode=REQUIRED", args);
        Assert.DoesNotContain("--set-gtid-purged=OFF", args);
        Assert.DoesNotContain("--column-statistics=0", args);

        var disabled = DumpArgumentBuilder.Build(Request(flavor: "MariaDB", tls: TlsMode.Disabled), "/tmp/client.cnf");
        Assert.Contains("--skip-ssl", disabled);
    }

    [Fact]
    public void BuildOptionFileContent_EscapesSpecialCharacters()
    {
        var content = DumpArgumentBuilder.BuildOptionFileContent("p@ss \"word\"\\x\ny");
        Assert.Equal("[client]\npassword=\"p@ss \\\"word\\\"\\\\x\\ny\"\n", content);
    }
}
