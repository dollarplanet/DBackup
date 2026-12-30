using BackupManager.Application;
using Microsoft.Data.Sqlite;

namespace BackupManager.Infrastructure;

public sealed class SqliteUploadJobRepository : IUploadJobRepository
{
    private const string SelectColumns = """
        RunId, ProfileId, ProfileName, FilePath, BackupCreatedAtUtc, Status, AttemptCount,
        NextAttemptAtUtc, StartedAtUtc, CompletedAtUtc, LastErrorCode, SafeErrorMessage,
        RemoteFileName, CreatedAtUtc, UpdatedAtUtc
        """;

    private readonly SqliteConnectionFactory _factory;
    private readonly TimeProvider _time;

    public SqliteUploadJobRepository(SqliteConnectionFactory factory, TimeProvider? timeProvider = null)
    {
        _factory = factory;
        _time = timeProvider ?? TimeProvider.System;
    }

    public async Task AddAsync(BackupUploadJob job, CancellationToken ct)
    {
        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            INSERT OR IGNORE INTO BackupUploadJob ({SelectColumns})
            VALUES (@runId, @profileId, @profileName, @filePath, @backupCreatedAt, @status, @attemptCount,
                    @nextAttemptAt, @startedAt, @completedAt, @lastErrorCode, @safeErrorMessage,
                    @remoteFileName, @createdAt, @updatedAt);
            """;
        Bind(command, job);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<BackupUploadJob?> GetAsync(Guid runId, CancellationToken ct)
    {
        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {SelectColumns} FROM BackupUploadJob WHERE RunId = @runId;";
        command.AddParameter("@runId", runId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? Map(reader) : null;
    }

    public async Task<IReadOnlyDictionary<Guid, BackupUploadJob>> GetByRunIdsAsync(
        IReadOnlyCollection<Guid> runIds,
        CancellationToken ct)
    {
        var ids = runIds.Distinct().ToList();
        var result = new Dictionary<Guid, BackupUploadJob>();
        if (ids.Count == 0)
        {
            return result;
        }

        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        var parameterNames = new List<string>();
        for (var i = 0; i < ids.Count; i++)
        {
            var name = $"@r{i}";
            parameterNames.Add(name);
            command.AddParameter(name, ids[i].ToString("D"));
        }

        command.CommandText = $"""
            SELECT {SelectColumns} FROM BackupUploadJob
            WHERE RunId IN ({string.Join(", ", parameterNames)});
            """;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var job = Map(reader);
            result[job.RunId] = job;
        }

        return result;
    }

    public async Task<IReadOnlyList<BackupUploadJob>> GetDueAsync(DateTime nowUtc, int limit, CancellationToken ct)
    {
        var list = new List<BackupUploadJob>();
        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {SelectColumns} FROM BackupUploadJob
            WHERE Status = 'Pending'
              AND (NextAttemptAtUtc IS NULL OR NextAttemptAtUtc <= @now)
            ORDER BY CreatedAtUtc
            LIMIT @limit;
            """;
        command.AddParameter("@now", SqliteConvert.ToIso(nowUtc));
        command.AddParameter("@limit", Math.Max(1, limit));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(Map(reader));
        }

        return list;
    }

    public async Task UpdateAsync(BackupUploadJob job, CancellationToken ct)
    {
        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE BackupUploadJob SET
                ProfileId = @profileId, ProfileName = @profileName, FilePath = @filePath,
                BackupCreatedAtUtc = @backupCreatedAt, Status = @status, AttemptCount = @attemptCount,
                NextAttemptAtUtc = @nextAttemptAt, StartedAtUtc = @startedAt, CompletedAtUtc = @completedAt,
                LastErrorCode = @lastErrorCode, SafeErrorMessage = @safeErrorMessage,
                RemoteFileName = @remoteFileName, CreatedAtUtc = @createdAt, UpdatedAtUtc = @updatedAt
            WHERE RunId = @runId;
            """;
        Bind(command, job);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task ResetUploadingAsync(CancellationToken ct)
    {
        await using var connection = await _factory.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE BackupUploadJob
            SET Status = 'Pending', StartedAtUtc = NULL, NextAttemptAtUtc = NULL, UpdatedAtUtc = @now
            WHERE Status = 'Uploading';
            """;
        command.AddParameter("@now", SqliteConvert.ToIso(_time.GetUtcNow().UtcDateTime));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static void Bind(SqliteCommand command, BackupUploadJob job)
    {
        command.AddParameter("@runId", job.RunId.ToString("D"));
        command.AddParameter("@profileId", job.ProfileId.ToString("D"));
        command.AddParameter("@profileName", job.ProfileName);
        command.AddParameter("@filePath", job.FilePath);
        command.AddParameter("@backupCreatedAt", SqliteConvert.ToIso(job.BackupCreatedAtUtc));
        command.AddParameter("@status", job.Status.ToString());
        command.AddParameter("@attemptCount", job.AttemptCount);
        command.AddParameter("@nextAttemptAt", SqliteConvert.ToIso(job.NextAttemptAtUtc));
        command.AddParameter("@startedAt", SqliteConvert.ToIso(job.StartedAtUtc));
        command.AddParameter("@completedAt", SqliteConvert.ToIso(job.CompletedAtUtc));
        command.AddParameter("@lastErrorCode", job.LastErrorCode);
        command.AddParameter("@safeErrorMessage", job.SafeErrorMessage);
        command.AddParameter("@remoteFileName", job.RemoteFileName);
        command.AddParameter("@createdAt", SqliteConvert.ToIso(job.CreatedAtUtc));
        command.AddParameter("@updatedAt", SqliteConvert.ToIso(job.UpdatedAtUtc));
    }

    private static BackupUploadJob Map(SqliteDataReader reader)
        => new()
        {
            RunId = Guid.Parse(reader.GetString(reader.GetOrdinal("RunId"))),
            ProfileId = Guid.Parse(reader.GetString(reader.GetOrdinal("ProfileId"))),
            ProfileName = reader.GetString(reader.GetOrdinal("ProfileName")),
            FilePath = reader.GetString(reader.GetOrdinal("FilePath")),
            BackupCreatedAtUtc = SqliteConvert.FromIso(reader.GetString(reader.GetOrdinal("BackupCreatedAtUtc"))),
            Status = Enum.TryParse<BackupUploadStatus>(reader.GetString(reader.GetOrdinal("Status")), out var status)
                ? status
                : BackupUploadStatus.Failed,
            AttemptCount = reader.GetInt32(reader.GetOrdinal("AttemptCount")),
            NextAttemptAtUtc = ReadNullableDate(reader, "NextAttemptAtUtc"),
            StartedAtUtc = ReadNullableDate(reader, "StartedAtUtc"),
            CompletedAtUtc = ReadNullableDate(reader, "CompletedAtUtc"),
            LastErrorCode = reader.IsDBNull(reader.GetOrdinal("LastErrorCode")) ? null : reader.GetString(reader.GetOrdinal("LastErrorCode")),
            SafeErrorMessage = reader.IsDBNull(reader.GetOrdinal("SafeErrorMessage")) ? null : reader.GetString(reader.GetOrdinal("SafeErrorMessage")),
            RemoteFileName = reader.IsDBNull(reader.GetOrdinal("RemoteFileName")) ? null : reader.GetString(reader.GetOrdinal("RemoteFileName")),
            CreatedAtUtc = SqliteConvert.FromIso(reader.GetString(reader.GetOrdinal("CreatedAtUtc"))),
            UpdatedAtUtc = SqliteConvert.FromIso(reader.GetString(reader.GetOrdinal("UpdatedAtUtc")))
        };

    private static DateTime? ReadNullableDate(SqliteDataReader reader, string column)
    {
        var ordinal = reader.GetOrdinal(column);
        return reader.IsDBNull(ordinal) ? null : SqliteConvert.FromIso(reader.GetString(ordinal));
    }
}
