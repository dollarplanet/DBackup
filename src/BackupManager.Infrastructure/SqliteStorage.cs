using System.Globalization;
using System.Text.Json;
using BackupManager.Application;
using BackupManager.Domain;
using Microsoft.Data.Sqlite;

namespace BackupManager.Infrastructure;

public sealed class SqliteConnectionFactory
{
    private readonly string _connectionString;

    public SqliteConnectionFactory(string databasePath)
    {
        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        DatabasePath = databasePath;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            ForeignKeys = true,
            DefaultTimeout = 10,
            Pooling = true
        }.ToString();
    }

    public string DatabasePath { get; }

    public SqliteConnection Create() => new(_connectionString);

    public async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var connection = Create();
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 10000;";
        await pragma.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return connection;
    }
}

public static class SqliteDatabaseInitializer
{
    private static readonly (int Version, string Sql)[] Migrations =
    [
        (1, """
            CREATE TABLE BackupProfile (
                Id TEXT PRIMARY KEY,
                Name TEXT NOT NULL COLLATE NOCASE,
                Host TEXT NOT NULL,
                Port INTEGER NOT NULL,
                DatabaseName TEXT NOT NULL,
                Username TEXT NOT NULL,
                SecretRef TEXT NOT NULL,
                TlsMode TEXT NOT NULL,
                TlsCaPath TEXT NULL,
                SelectedTablesJson TEXT NOT NULL,
                OutputDirectory TEXT NOT NULL,
                FileNamePattern TEXT NOT NULL,
                ScheduleEnabled INTEGER NOT NULL,
                ScheduleKind TEXT NOT NULL,
                ScheduleTime TEXT NULL,
                ScheduleDays TEXT NOT NULL,
                TimeZoneId TEXT NOT NULL,
                IsEnabled INTEGER NOT NULL,
                CreatedAtUtc TEXT NOT NULL,
                UpdatedAtUtc TEXT NOT NULL,
                LastRunAtUtc TEXT NULL
            );

            CREATE UNIQUE INDEX UX_BackupProfile_Name ON BackupProfile(Name COLLATE NOCASE);

            CREATE TABLE BackupRun (
                Id TEXT PRIMARY KEY,
                ProfileId TEXT NOT NULL REFERENCES BackupProfile(Id) ON DELETE CASCADE,
                TriggerType TEXT NOT NULL,
                Status TEXT NOT NULL,
                CreatedAtUtc TEXT NOT NULL,
                StartedAtUtc TEXT NULL,
                FinishedAtUtc TEXT NULL,
                DurationMs INTEGER NULL,
                OutputPath TEXT NULL,
                PartialPath TEXT NULL,
                OutputBytes INTEGER NOT NULL DEFAULT 0,
                ErrorCode TEXT NULL,
                SafeErrorMessage TEXT NULL,
                ToolVersion TEXT NULL,
                TablesSnapshotJson TEXT NOT NULL DEFAULT '[]'
            );

            CREATE INDEX IX_BackupRun_Profile_Started ON BackupRun(ProfileId, StartedAtUtc DESC);
            CREATE INDEX IX_BackupRun_Status_Started ON BackupRun(Status, StartedAtUtc);
            CREATE UNIQUE INDEX UX_BackupRun_ActiveProfile ON BackupRun(ProfileId)
                WHERE Status IN ('Queued', 'Running');

            CREATE TABLE AppSettings (
                Key TEXT PRIMARY KEY,
                Value TEXT NOT NULL
            );
            """),
        (2, """
            ALTER TABLE BackupProfile ADD COLUMN HasPassword INTEGER NOT NULL DEFAULT 1;
            """),
        (3, """
            ALTER TABLE BackupProfile ADD COLUMN CompressOutput INTEGER NOT NULL DEFAULT 0;
            """),
        (4, """
            CREATE TABLE BackupUploadJob (
                RunId TEXT PRIMARY KEY REFERENCES BackupRun(Id) ON DELETE CASCADE,
                ProfileId TEXT NOT NULL,
                ProfileName TEXT NOT NULL,
                FilePath TEXT NOT NULL,
                BackupCreatedAtUtc TEXT NOT NULL,
                Status TEXT NOT NULL,
                AttemptCount INTEGER NOT NULL DEFAULT 0,
                NextAttemptAtUtc TEXT NULL,
                StartedAtUtc TEXT NULL,
                CompletedAtUtc TEXT NULL,
                LastErrorCode TEXT NULL,
                SafeErrorMessage TEXT NULL,
                RemoteFileName TEXT NULL,
                CreatedAtUtc TEXT NOT NULL,
                UpdatedAtUtc TEXT NOT NULL
            );

            CREATE INDEX IX_BackupUploadJob_Status_Next
                ON BackupUploadJob(Status, NextAttemptAtUtc, CreatedAtUtc);
            """),
        (5, """
            ALTER TABLE BackupProfile ADD COLUMN AutoUploadEnabled INTEGER NOT NULL DEFAULT 0;

            UPDATE BackupProfile
            SET AutoUploadEnabled = CASE
                WHEN EXISTS (
                    SELECT 1 FROM AppSettings
                    WHERE Key = 'CloudUploadEnabled' AND LOWER(Value) = 'true'
                ) THEN 1 ELSE 0 END;

            DELETE FROM AppSettings WHERE Key = 'CloudUploadEnabled';
            """)
    ];

    public static int LatestVersion => Migrations[^1].Version;

    public static async Task InitializeAsync(SqliteConnectionFactory factory, CancellationToken ct = default)
    {
        await using var connection = factory.Create();
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode = WAL; PRAGMA busy_timeout = 10000;";
            await pragma.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        int currentVersion;
        await using (var versionCommand = connection.CreateCommand())
        {
            versionCommand.CommandText = "PRAGMA user_version;";
            currentVersion = Convert.ToInt32(await versionCommand.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }

        foreach (var migration in Migrations.Where(m => m.Version > currentVersion).OrderBy(m => m.Version))
        {
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = migration.Sql;
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var setVersion = connection.CreateCommand())
            {
                setVersion.Transaction = transaction;
                setVersion.CommandText = $"PRAGMA user_version = {migration.Version};";
                await setVersion.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
    }
}

internal static class SqliteConvert
{
    public static string ToIso(DateTime utc)
        => utc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public static string? ToIso(DateTime? utc)
        => utc is null ? null : ToIso(utc.Value);

    public static DateTime FromIso(string value)
    {
        var parsed = DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        return parsed.Kind == DateTimeKind.Utc ? parsed : parsed.ToUniversalTime();
    }

    public static DateTime? FromIsoNullable(object? value)
        => value is null or DBNull ? null : FromIso((string)value);

    public static object DbValue(object? value) => value ?? DBNull.Value;

    public static SqliteParameter AddParameter(this SqliteCommand command, string name, object? value)
        => command.Parameters.AddWithValue(name, DbValue(value));
}

public sealed class SqliteProfileRepository : IProfileRepository
{
    private readonly SqliteConnectionFactory _factory;

    public SqliteProfileRepository(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task<IReadOnlyList<BackupProfile>> GetAllAsync(CancellationToken ct)
    {
        var result = new List<BackupProfile>();
        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM BackupProfile ORDER BY Name COLLATE NOCASE;";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(Map(reader));
        }

        return result;
    }

    public async Task<BackupProfile?> GetByIdAsync(Guid id, CancellationToken ct)
    {
        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM BackupProfile WHERE Id = @id;";
        command.AddParameter("@id", id.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? Map(reader) : null;
    }

    public async Task AddAsync(BackupProfile profile, CancellationToken ct)
    {
        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO BackupProfile (
                Id, Name, Host, Port, DatabaseName, Username, SecretRef, HasPassword, TlsMode, TlsCaPath,
                SelectedTablesJson, OutputDirectory, FileNamePattern, CompressOutput, AutoUploadEnabled,
                ScheduleEnabled, ScheduleKind, ScheduleTime, ScheduleDays, TimeZoneId, IsEnabled,
                CreatedAtUtc, UpdatedAtUtc, LastRunAtUtc)
            VALUES (
                @id, @name, @host, @port, @database, @username, @secretRef, @hasPassword, @tlsMode, @tlsCaPath,
                @tables, @outputDir, @pattern, @compressOutput, @autoUploadEnabled, @scheduleEnabled, @scheduleKind,
                @scheduleTime, @scheduleDays, @timeZone, @isEnabled, @createdAt, @updatedAt, @lastRunAt);
            """;
        Bind(command, profile);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task UpdateAsync(BackupProfile profile, CancellationToken ct)
    {
        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE BackupProfile SET
                Name = @name, Host = @host, Port = @port, DatabaseName = @database, Username = @username,
                SecretRef = @secretRef, HasPassword = @hasPassword, TlsMode = @tlsMode, TlsCaPath = @tlsCaPath,
                SelectedTablesJson = @tables, OutputDirectory = @outputDir, FileNamePattern = @pattern,
                CompressOutput = @compressOutput, AutoUploadEnabled = @autoUploadEnabled,
                ScheduleEnabled = @scheduleEnabled, ScheduleKind = @scheduleKind,
                ScheduleTime = @scheduleTime, ScheduleDays = @scheduleDays, TimeZoneId = @timeZone,
                IsEnabled = @isEnabled, CreatedAtUtc = @createdAt, UpdatedAtUtc = @updatedAt, LastRunAtUtc = @lastRunAt
            WHERE Id = @id;
            """;
        Bind(command, profile);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM BackupProfile WHERE Id = @id;";
        command.AddParameter("@id", id.ToString("D"));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> ExistsNameAsync(string name, Guid? excludeId, CancellationToken ct)
    {
        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM BackupProfile
                WHERE Name = @name COLLATE NOCASE
                  AND (@excludeId IS NULL OR Id <> @excludeId));
            """;
        command.AddParameter("@name", name.Trim());
        command.AddParameter("@excludeId", excludeId?.ToString("D"));
        var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt64(result, CultureInfo.InvariantCulture) == 1;
    }

    public async Task UpdateLastRunAsync(Guid id, DateTime lastRunAtUtc, CancellationToken ct)
    {
        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE BackupProfile SET LastRunAtUtc = @lastRun WHERE Id = @id;";
        command.AddParameter("@lastRun", SqliteConvert.ToIso(lastRunAtUtc));
        command.AddParameter("@id", id.ToString("D"));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static void Bind(SqliteCommand command, BackupProfile profile)
    {
        command.AddParameter("@id", profile.Id.ToString("D"));
        command.AddParameter("@name", profile.Name);
        command.AddParameter("@host", profile.Host);
        command.AddParameter("@port", profile.Port);
        command.AddParameter("@database", profile.DatabaseName);
        command.AddParameter("@username", profile.Username);
        command.AddParameter("@secretRef", profile.SecretRef);
        command.AddParameter("@hasPassword", profile.HasPassword ? 1 : 0);
        command.AddParameter("@tlsMode", profile.TlsMode.ToString());
        command.AddParameter("@tlsCaPath", profile.TlsCaPath);
        command.AddParameter("@tables", JsonSerializer.Serialize(profile.SelectedTables));
        command.AddParameter("@outputDir", profile.OutputDirectory);
        command.AddParameter("@pattern", profile.FileNamePattern);
        command.AddParameter("@compressOutput", profile.CompressOutput ? 1 : 0);
        command.AddParameter("@autoUploadEnabled", profile.AutoUploadEnabled ? 1 : 0);
        command.AddParameter("@scheduleEnabled", profile.ScheduleEnabled ? 1 : 0);
        command.AddParameter("@scheduleKind", profile.ScheduleKind.ToString());
        command.AddParameter("@scheduleTime", profile.ScheduleTime?.ToString("HH:mm", CultureInfo.InvariantCulture));
        command.AddParameter("@scheduleDays", JsonSerializer.Serialize(profile.ScheduleDays.Select(d => (int)d).ToList()));
        command.AddParameter("@timeZone", profile.TimeZoneId);
        command.AddParameter("@isEnabled", profile.IsEnabled ? 1 : 0);
        command.AddParameter("@createdAt", SqliteConvert.ToIso(profile.CreatedAtUtc));
        command.AddParameter("@updatedAt", SqliteConvert.ToIso(profile.UpdatedAtUtc));
        command.AddParameter("@lastRunAt", SqliteConvert.ToIso(profile.LastRunAtUtc));
    }

    private static BackupProfile Map(SqliteDataReader reader)
    {
        var profile = new BackupProfile
        {
            Id = Guid.Parse(reader.GetString(reader.GetOrdinal("Id"))),
            Name = reader.GetString(reader.GetOrdinal("Name")),
            Host = reader.GetString(reader.GetOrdinal("Host")),
            Port = reader.GetInt32(reader.GetOrdinal("Port")),
            DatabaseName = reader.GetString(reader.GetOrdinal("DatabaseName")),
            Username = reader.GetString(reader.GetOrdinal("Username")),
            SecretRef = reader.GetString(reader.GetOrdinal("SecretRef")),
            HasPassword = reader.GetInt64(reader.GetOrdinal("HasPassword")) == 1,
            TlsMode = Enum.TryParse<TlsMode>(reader.GetString(reader.GetOrdinal("TlsMode")), out var tls) ? tls : TlsMode.Required,
            TlsCaPath = reader.IsDBNull(reader.GetOrdinal("TlsCaPath")) ? null : reader.GetString(reader.GetOrdinal("TlsCaPath")),
            SelectedTables = JsonSerializer.Deserialize<List<string>>(reader.GetString(reader.GetOrdinal("SelectedTablesJson"))) ?? new List<string>(),
            OutputDirectory = reader.GetString(reader.GetOrdinal("OutputDirectory")),
            FileNamePattern = reader.GetString(reader.GetOrdinal("FileNamePattern")),
            CompressOutput = reader.GetInt64(reader.GetOrdinal("CompressOutput")) == 1,
            AutoUploadEnabled = reader.GetInt64(reader.GetOrdinal("AutoUploadEnabled")) == 1,
            ScheduleEnabled = reader.GetInt64(reader.GetOrdinal("ScheduleEnabled")) == 1,
            ScheduleKind = Enum.TryParse<ScheduleKind>(reader.GetString(reader.GetOrdinal("ScheduleKind")), out var kind) ? kind : ScheduleKind.Daily,
            TimeZoneId = reader.GetString(reader.GetOrdinal("TimeZoneId")),
            IsEnabled = reader.GetInt64(reader.GetOrdinal("IsEnabled")) == 1,
            CreatedAtUtc = SqliteConvert.FromIso(reader.GetString(reader.GetOrdinal("CreatedAtUtc"))),
            UpdatedAtUtc = SqliteConvert.FromIso(reader.GetString(reader.GetOrdinal("UpdatedAtUtc")))
        };

        var timeOrdinal = reader.GetOrdinal("ScheduleTime");
        if (!reader.IsDBNull(timeOrdinal) && TimeOnly.TryParseExact(reader.GetString(timeOrdinal), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            profile.ScheduleTime = time;
        }

        var daysJson = reader.GetString(reader.GetOrdinal("ScheduleDays"));
        try
        {
            var days = JsonSerializer.Deserialize<List<int>>(daysJson) ?? new List<int>();
            profile.ScheduleDays = days.Where(d => d is >= 0 and <= 6).Select(d => (DayOfWeek)d).Distinct().ToList();
        }
        catch (JsonException)
        {
            profile.ScheduleDays = new List<DayOfWeek>();
        }

        profile.LastRunAtUtc = SqliteConvert.FromIsoNullable(reader.IsDBNull(reader.GetOrdinal("LastRunAtUtc")) ? null : reader.GetString(reader.GetOrdinal("LastRunAtUtc")));
        return profile;
    }
}

public sealed class SqliteRunRepository : IRunRepository
{
    private const string SelectColumns = """
        Id, ProfileId, TriggerType, Status, CreatedAtUtc, StartedAtUtc, FinishedAtUtc, DurationMs,
        OutputPath, PartialPath, OutputBytes, ErrorCode, SafeErrorMessage, ToolVersion, TablesSnapshotJson
        """;

    private readonly SqliteConnectionFactory _factory;

    public SqliteRunRepository(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task AddAsync(BackupRun run, CancellationToken ct)
    {
        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            INSERT INTO BackupRun ({SelectColumns})
            VALUES (@id, @profileId, @trigger, @status, @createdAt, @startedAt, @finishedAt, @durationMs,
                    @outputPath, @partialPath, @outputBytes, @errorCode, @safeMessage, @toolVersion, @tables);
            """;
        Bind(command, run);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task UpdateAsync(BackupRun run, CancellationToken ct)
    {
        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE BackupRun SET
                ProfileId = @profileId, TriggerType = @trigger, Status = @status, CreatedAtUtc = @createdAt,
                StartedAtUtc = @startedAt, FinishedAtUtc = @finishedAt, DurationMs = @durationMs,
                OutputPath = @outputPath, PartialPath = @partialPath, OutputBytes = @outputBytes,
                ErrorCode = @errorCode, SafeErrorMessage = @safeMessage, ToolVersion = @toolVersion,
                TablesSnapshotJson = @tables
            WHERE Id = @id;
            """;
        Bind(command, run);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<BackupRun?> GetByIdAsync(Guid id, CancellationToken ct)
    {
        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SelectColumns} FROM BackupRun WHERE Id = @id;";
        command.AddParameter("@id", id.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? Map(reader) : null;
    }

    public async Task<IReadOnlyList<BackupRun>> GetActiveRunsAsync(CancellationToken ct)
    {
        var list = new List<BackupRun>();
        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SelectColumns} FROM BackupRun WHERE Status IN ('Queued', 'Running') ORDER BY CreatedAtUtc;";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(Map(reader));
        }

        return list;
    }

    public async Task<IReadOnlyList<BackupRun>> GetRunsAsync(Guid profileId, int offset, int limit, CancellationToken ct)
    {
        var list = new List<BackupRun>();
        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {SelectColumns} FROM BackupRun
            WHERE ProfileId = @profileId
            ORDER BY COALESCE(StartedAtUtc, CreatedAtUtc) DESC, CreatedAtUtc DESC
            LIMIT @limit OFFSET @offset;
            """;
        command.AddParameter("@profileId", profileId.ToString("D"));
        command.AddParameter("@limit", Math.Max(1, limit));
        command.AddParameter("@offset", Math.Max(0, offset));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(Map(reader));
        }

        return list;
    }

    public async Task<BackupRun?> GetLatestAsync(Guid profileId, CancellationToken ct)
    {
        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {SelectColumns} FROM BackupRun
            WHERE ProfileId = @profileId
            ORDER BY COALESCE(StartedAtUtc, CreatedAtUtc) DESC, CreatedAtUtc DESC
            LIMIT 1;
            """;
        command.AddParameter("@profileId", profileId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? Map(reader) : null;
    }

    public async Task<IReadOnlyDictionary<Guid, BackupRun>> GetLatestForProfilesAsync(IEnumerable<Guid> profileIds, CancellationToken ct)
    {
        var ids = profileIds.Distinct().ToList();
        var result = new Dictionary<Guid, BackupRun>();
        if (ids.Count == 0)
        {
            return result;
        }

        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        var parameterNames = new List<string>();
        for (var i = 0; i < ids.Count; i++)
        {
            var name = $"@p{i}";
            parameterNames.Add(name);
            command.AddParameter(name, ids[i].ToString("D"));
        }

        command.CommandText = $"""
            SELECT {SelectColumns} FROM (
                SELECT *, ROW_NUMBER() OVER (
                    PARTITION BY ProfileId
                    ORDER BY COALESCE(StartedAtUtc, CreatedAtUtc) DESC, CreatedAtUtc DESC) AS rn
                FROM BackupRun
                WHERE ProfileId IN ({string.Join(", ", parameterNames)})
            ) WHERE rn = 1;
            """;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var run = Map(reader);
            result[run.ProfileId] = run;
        }

        return result;
    }

    public async Task<int> CountAsync(Guid profileId, CancellationToken ct)
    {
        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM BackupRun WHERE ProfileId = @profileId;";
        command.AddParameter("@profileId", profileId.ToString("D"));
        var count = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt32(count, CultureInfo.InvariantCulture);
    }

    private static void Bind(SqliteCommand command, BackupRun run)
    {
        command.AddParameter("@id", run.Id.ToString("D"));
        command.AddParameter("@profileId", run.ProfileId.ToString("D"));
        command.AddParameter("@trigger", run.TriggerType.ToString());
        command.AddParameter("@status", run.Status.ToString());
        command.AddParameter("@createdAt", SqliteConvert.ToIso(run.CreatedAtUtc));
        command.AddParameter("@startedAt", SqliteConvert.ToIso(run.StartedAtUtc));
        command.AddParameter("@finishedAt", SqliteConvert.ToIso(run.FinishedAtUtc));
        command.AddParameter("@durationMs", run.DurationMs);
        command.AddParameter("@outputPath", run.OutputPath);
        command.AddParameter("@partialPath", run.PartialPath);
        command.AddParameter("@outputBytes", run.OutputBytes);
        command.AddParameter("@errorCode", run.ErrorCode);
        command.AddParameter("@safeMessage", run.SafeErrorMessage);
        command.AddParameter("@toolVersion", run.ToolVersion);
        command.AddParameter("@tables", run.TablesSnapshotJson);
    }

    private static BackupRun Map(SqliteDataReader reader)
    {
        return new BackupRun
        {
            Id = Guid.Parse(reader.GetString(reader.GetOrdinal("Id"))),
            ProfileId = Guid.Parse(reader.GetString(reader.GetOrdinal("ProfileId"))),
            TriggerType = Enum.TryParse<TriggerType>(reader.GetString(reader.GetOrdinal("TriggerType")), out var trigger) ? trigger : TriggerType.Manual,
            Status = Enum.TryParse<RunStatus>(reader.GetString(reader.GetOrdinal("Status")), out var status) ? status : RunStatus.Failed,
            CreatedAtUtc = SqliteConvert.FromIso(reader.GetString(reader.GetOrdinal("CreatedAtUtc"))),
            StartedAtUtc = reader.IsDBNull(reader.GetOrdinal("StartedAtUtc")) ? null : SqliteConvert.FromIso(reader.GetString(reader.GetOrdinal("StartedAtUtc"))),
            FinishedAtUtc = reader.IsDBNull(reader.GetOrdinal("FinishedAtUtc")) ? null : SqliteConvert.FromIso(reader.GetString(reader.GetOrdinal("FinishedAtUtc"))),
            DurationMs = reader.IsDBNull(reader.GetOrdinal("DurationMs")) ? null : reader.GetInt64(reader.GetOrdinal("DurationMs")),
            OutputPath = reader.IsDBNull(reader.GetOrdinal("OutputPath")) ? null : reader.GetString(reader.GetOrdinal("OutputPath")),
            PartialPath = reader.IsDBNull(reader.GetOrdinal("PartialPath")) ? null : reader.GetString(reader.GetOrdinal("PartialPath")),
            OutputBytes = reader.GetInt64(reader.GetOrdinal("OutputBytes")),
            ErrorCode = reader.IsDBNull(reader.GetOrdinal("ErrorCode")) ? null : reader.GetString(reader.GetOrdinal("ErrorCode")),
            SafeErrorMessage = reader.IsDBNull(reader.GetOrdinal("SafeErrorMessage")) ? null : reader.GetString(reader.GetOrdinal("SafeErrorMessage")),
            ToolVersion = reader.IsDBNull(reader.GetOrdinal("ToolVersion")) ? null : reader.GetString(reader.GetOrdinal("ToolVersion")),
            TablesSnapshotJson = reader.GetString(reader.GetOrdinal("TablesSnapshotJson"))
        };
    }
}

public sealed class SqliteSettingsRepository : IAppSettingsRepository
{
    private readonly SqliteConnectionFactory _factory;

    public SqliteSettingsRepository(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Key, Value FROM AppSettings;";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result[reader.GetString(0)] = reader.GetString(1);
        }

        return result;
    }

    public async Task SetAsync(string key, string value, CancellationToken ct)
    {
        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO AppSettings (Key, Value) VALUES (@key, @value)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
            """;
        command.AddParameter("@key", key);
        command.AddParameter("@value", value);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
