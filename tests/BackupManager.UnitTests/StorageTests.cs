using BackupManager.Application;
using BackupManager.Domain;
using BackupManager.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BackupManager.UnitTests;

public class SqliteStorageTests
{
    [Fact]
    public async Task Initialize_IsIdempotent_AndSetsVersion()
    {
        await using var ctx = await TestContext.CreateAsync();
        await SqliteDatabaseInitializer.InitializeAsync(ctx.Factory);

        await using var connection = await ctx.Factory.OpenAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(await command.ExecuteScalarAsync());
        Assert.Equal(SqliteDatabaseInitializer.LatestVersion, version);
    }

    [Fact]
    public async Task ProfileCrud_RoundTripsAllFields()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = ctx.NewProfile("Billing Harian");
        profile.ScheduleEnabled = true;
        profile.ScheduleKind = ScheduleKind.Weekly;
        profile.ScheduleTime = new TimeOnly(3, 45);
        profile.ScheduleDays = [DayOfWeek.Monday, DayOfWeek.Friday];
        profile.HasPassword = false;
        profile.TlsMode = TlsMode.Preferred;
        profile.TlsCaPath = "/etc/ssl/ca.pem";
        profile.CompressOutput = true;
        profile.AutoUploadEnabled = true;

        await ctx.ProfileRepository.AddAsync(profile, CancellationToken.None);
        var loaded = await ctx.ProfileRepository.GetByIdAsync(profile.Id, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal(profile.Name, loaded!.Name);
        Assert.Equal(profile.Host, loaded.Host);
        Assert.Equal(profile.Port, loaded.Port);
        Assert.Equal(profile.SecretRef, loaded.SecretRef);
        Assert.False(loaded.HasPassword);
        Assert.Equal(TlsMode.Preferred, loaded.TlsMode);
        Assert.Equal("/etc/ssl/ca.pem", loaded.TlsCaPath);
        Assert.True(loaded.CompressOutput);
        Assert.True(loaded.AutoUploadEnabled);
        Assert.Equal(["users", "orders"], loaded.SelectedTables);
        Assert.True(loaded.ScheduleEnabled);
        Assert.Equal(ScheduleKind.Weekly, loaded.ScheduleKind);
        Assert.Equal(new TimeOnly(3, 45), loaded.ScheduleTime);
        Assert.Equal([DayOfWeek.Monday, DayOfWeek.Friday], loaded.ScheduleDays);
        Assert.Equal(profile.CreatedAtUtc, loaded.CreatedAtUtc);
        Assert.Null(loaded.LastRunAtUtc);

        loaded.Name = "Billing Malam";
        loaded.SelectedTables = ["invoices"];
        loaded.IsEnabled = false;
        loaded.CompressOutput = false;
        loaded.AutoUploadEnabled = false;
        await ctx.ProfileRepository.UpdateAsync(loaded, CancellationToken.None);
        var updated = await ctx.ProfileRepository.GetByIdAsync(profile.Id, CancellationToken.None);
        Assert.Equal("Billing Malam", updated!.Name);
        Assert.Equal(["invoices"], updated.SelectedTables);
        Assert.False(updated.IsEnabled);
        Assert.False(updated.CompressOutput);
        Assert.False(updated.AutoUploadEnabled);

        await ctx.ProfileRepository.UpdateLastRunAsync(profile.Id, new DateTime(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc), CancellationToken.None);
        var withRun = await ctx.ProfileRepository.GetByIdAsync(profile.Id, CancellationToken.None);
        Assert.Equal(new DateTime(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc), withRun!.LastRunAtUtc);
    }

    [Fact]
    public async Task Migration_FromSchemaV1_AddsHasPasswordDefaultingToTrue()
    {
        var root = Path.Combine(Path.GetTempPath(), "dbackup-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var dbPath = Path.Combine(root, "v1.db");
        try
        {
            var factory = new SqliteConnectionFactory(dbPath);
            await using (var connection = factory.Create())
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE BackupProfile (
                        Id TEXT PRIMARY KEY, Name TEXT NOT NULL COLLATE NOCASE, Host TEXT NOT NULL, Port INTEGER NOT NULL,
                        DatabaseName TEXT NOT NULL, Username TEXT NOT NULL, SecretRef TEXT NOT NULL, TlsMode TEXT NOT NULL,
                        TlsCaPath TEXT NULL, SelectedTablesJson TEXT NOT NULL, OutputDirectory TEXT NOT NULL,
                        FileNamePattern TEXT NOT NULL, ScheduleEnabled INTEGER NOT NULL, ScheduleKind TEXT NOT NULL,
                        ScheduleTime TEXT NULL, ScheduleDays TEXT NOT NULL, TimeZoneId TEXT NOT NULL, IsEnabled INTEGER NOT NULL,
                        CreatedAtUtc TEXT NOT NULL, UpdatedAtUtc TEXT NOT NULL, LastRunAtUtc TEXT NULL);
                    CREATE TABLE BackupRun (
                        Id TEXT PRIMARY KEY, ProfileId TEXT NOT NULL REFERENCES BackupProfile(Id) ON DELETE CASCADE,
                        TriggerType TEXT NOT NULL, Status TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL, StartedAtUtc TEXT NULL,
                        FinishedAtUtc TEXT NULL, DurationMs INTEGER NULL, OutputPath TEXT NULL, PartialPath TEXT NULL,
                        OutputBytes INTEGER NOT NULL DEFAULT 0, ErrorCode TEXT NULL, SafeErrorMessage TEXT NULL,
                        ToolVersion TEXT NULL, TablesSnapshotJson TEXT NOT NULL DEFAULT '[]');
                    CREATE TABLE AppSettings (Key TEXT PRIMARY KEY, Value TEXT NOT NULL);
                    INSERT INTO BackupProfile VALUES (
                        '11111111-1111-1111-1111-111111111111', 'Legacy', 'db.local', 3306, 'billing', 'backup', 'ref-1',
                        'Required', NULL, '["users"]', '/tmp/out', '{profile}_{timestamp}_{id}.sql', 0, 'Daily', '02:00', '[]',
                        'UTC', 1, '2026-01-01T00:00:00.0000000Z', '2026-01-01T00:00:00.0000000Z', NULL);
                    PRAGMA user_version = 1;
                    """;
                await command.ExecuteNonQueryAsync();
            }

            await SqliteDatabaseInitializer.InitializeAsync(factory);

            var repository = new SqliteProfileRepository(factory);
            var legacy = await repository.GetByIdAsync(Guid.Parse("11111111-1111-1111-1111-111111111111"), CancellationToken.None);
            Assert.NotNull(legacy);
            Assert.True(legacy!.HasPassword);
            Assert.False(legacy.CompressOutput);
            Assert.False(legacy.AutoUploadEnabled);
            Assert.Equal("Legacy", legacy.Name);

            await using (var connection = factory.Create())
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA user_version;";
                Assert.Equal(SqliteDatabaseInitializer.LatestVersion, Convert.ToInt32(await command.ExecuteScalarAsync()));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Migration_FromSchemaV4_MovesGlobalAutoUploadSettingToProfiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "dbackup-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var dbPath = Path.Combine(root, "v4.db");
        try
        {
            var factory = new SqliteConnectionFactory(dbPath);
            await using (var connection = factory.Create())
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE BackupProfile (Id TEXT PRIMARY KEY);
                    CREATE TABLE AppSettings (Key TEXT PRIMARY KEY, Value TEXT NOT NULL);
                    INSERT INTO BackupProfile (Id) VALUES ('11111111-1111-1111-1111-111111111111');
                    INSERT INTO AppSettings (Key, Value) VALUES ('CloudUploadEnabled', 'True');
                    PRAGMA user_version = 4;
                    """;
                await command.ExecuteNonQueryAsync();
            }

            await SqliteDatabaseInitializer.InitializeAsync(factory);

            await using (var connection = factory.Create())
            {
                await connection.OpenAsync();
                await using (var check = connection.CreateCommand())
                {
                    check.CommandText = "SELECT AutoUploadEnabled FROM BackupProfile;";
                    Assert.Equal(1L, Convert.ToInt64(await check.ExecuteScalarAsync()));
                }

                await using (var check = connection.CreateCommand())
                {
                    check.CommandText = "SELECT COUNT(*) FROM AppSettings WHERE Key = 'CloudUploadEnabled';";
                    Assert.Equal(0L, Convert.ToInt64(await check.ExecuteScalarAsync()));
                }
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ProfileName_IsUniqueCaseInsensitive_IgnoringOwnId()
    {
        await using var ctx = await TestContext.CreateAsync();
        var first = await ctx.AddProfileAsync(ctx.NewProfile("Billing"));

        Assert.True(await ctx.ProfileRepository.ExistsNameAsync("billing", null, CancellationToken.None));
        Assert.True(await ctx.ProfileRepository.ExistsNameAsync("BILLING", Guid.NewGuid(), CancellationToken.None));
        Assert.False(await ctx.ProfileRepository.ExistsNameAsync("BILLING", first.Id, CancellationToken.None));

        await Assert.ThrowsAsync<SqliteException>(() =>
            ctx.ProfileRepository.AddAsync(ctx.NewProfile("BILLING"), CancellationToken.None));
    }

    [Fact]
    public async Task RunRepository_OrdersPagesAndFindsLatest()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = await ctx.AddProfileAsync(ctx.NewProfile());
        var other = await ctx.AddProfileAsync(ctx.NewProfile("Lainnya"));

        for (var i = 0; i < 5; i++)
        {
            var run = new BackupRun
            {
                Id = Guid.NewGuid(),
                ProfileId = profile.Id,
                TriggerType = i % 2 == 0 ? TriggerType.Manual : TriggerType.Scheduled,
                Status = RunStatus.Succeeded,
                CreatedAtUtc = new DateTime(2026, 12, 29, 10, i, 0, DateTimeKind.Utc),
                StartedAtUtc = new DateTime(2026, 12, 29, 10, i, 0, DateTimeKind.Utc),
                FinishedAtUtc = new DateTime(2026, 12, 29, 10, i, 5, DateTimeKind.Utc),
                DurationMs = 5000,
                OutputPath = $"/out/file{i}.sql",
                OutputBytes = 100 * (i + 1),
                TablesSnapshotJson = "[\"users\"]"
            };
            await ctx.RunRepository.AddAsync(run, CancellationToken.None);
            await Task.Delay(2);
        }

        var latestOther = new BackupRun
        {
            Id = Guid.NewGuid(),
            ProfileId = other.Id,
            TriggerType = TriggerType.Manual,
            Status = RunStatus.Failed,
            CreatedAtUtc = new DateTime(2026, 12, 29, 11, 0, 0, DateTimeKind.Utc),
            ErrorCode = ErrorCodes.DumpFailed,
            SafeErrorMessage = "Gagal"
        };
        await ctx.RunRepository.AddAsync(latestOther, CancellationToken.None);

        var page1 = await ctx.RunRepository.GetRunsAsync(profile.Id, 0, 2, CancellationToken.None);
        Assert.Equal(2, page1.Count);
        Assert.Equal(100 * 5, page1[0].OutputBytes);
        Assert.Equal(100 * 4, page1[1].OutputBytes);

        var page2 = await ctx.RunRepository.GetRunsAsync(profile.Id, 2, 2, CancellationToken.None);
        Assert.Equal(2, page2.Count);
        Assert.Equal(100 * 3, page2[0].OutputBytes);

        Assert.Equal(5, await ctx.RunRepository.CountAsync(profile.Id, CancellationToken.None));

        var latest = await ctx.RunRepository.GetLatestAsync(profile.Id, CancellationToken.None);
        Assert.Equal(100 * 5, latest!.OutputBytes);

        var latestMap = await ctx.RunRepository.GetLatestForProfilesAsync([profile.Id, other.Id], CancellationToken.None);
        Assert.Equal(2, latestMap.Count);
        Assert.Equal(RunStatus.Failed, latestMap[other.Id].Status);
        Assert.Equal(100 * 5, latestMap[profile.Id].OutputBytes);
    }

    [Fact]
    public async Task ActiveRun_IsUniquePerProfile_AndCascadeDeleteRemovesHistory()
    {
        await using var ctx = await TestContext.CreateAsync();
        var profile = await ctx.AddProfileAsync(ctx.NewProfile());
        var active = new BackupRun
        {
            Id = Guid.NewGuid(),
            ProfileId = profile.Id,
            TriggerType = TriggerType.Manual,
            Status = RunStatus.Running,
            CreatedAtUtc = DateTime.UtcNow,
            StartedAtUtc = DateTime.UtcNow
        };
        await ctx.RunRepository.AddAsync(active, CancellationToken.None);

        var duplicate = new BackupRun
        {
            Id = Guid.NewGuid(),
            ProfileId = profile.Id,
            TriggerType = TriggerType.Scheduled,
            Status = RunStatus.Queued,
            CreatedAtUtc = DateTime.UtcNow
        };
        await Assert.ThrowsAsync<SqliteException>(() => ctx.RunRepository.AddAsync(duplicate, CancellationToken.None));

        var activeRuns = await ctx.RunRepository.GetActiveRunsAsync(CancellationToken.None);
        Assert.Single(activeRuns);
        Assert.Equal(active.Id, activeRuns[0].Id);

        await ctx.ProfileRepository.DeleteAsync(profile.Id, CancellationToken.None);
        Assert.Equal(0, await ctx.RunRepository.CountAsync(profile.Id, CancellationToken.None));
        Assert.Empty(await ctx.RunRepository.GetActiveRunsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SettingsRepository_UpsertsValues()
    {
        await using var ctx = await TestContext.CreateAsync();
        await ctx.SettingsRepository.SetAsync("GlobalParallelism", "3", CancellationToken.None);
        await ctx.SettingsRepository.SetAsync("GlobalParallelism", "4", CancellationToken.None);
        await ctx.SettingsRepository.SetAsync("DumpToolPath", "/opt/mysqldump", CancellationToken.None);

        var all = await ctx.SettingsRepository.GetAllAsync(CancellationToken.None);
        Assert.Equal("4", all["GlobalParallelism"]);
        Assert.Equal("/opt/mysqldump", all["DumpToolPath"]);

        var service = new SettingsService(ctx.SettingsRepository);
        var settings = await service.GetAsync(CancellationToken.None);
        Assert.Equal(4, settings.GlobalParallelism);
        Assert.Equal("/opt/mysqldump", settings.DumpToolPath);
        Assert.Equal(15, settings.ConnectTimeoutSeconds);
        Assert.Equal(60, settings.ShutdownTimeoutSeconds);
        Assert.Equal(24, settings.PartialCleanupHours);
    }
}
