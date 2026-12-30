using System.Globalization;
using Microsoft.Data.Sqlite;

namespace BackupManager.WebApi;

public sealed record StoredUpload(
    string Instance,
    Guid BackupId,
    string Sha256,
    string OriginalFileName,
    string StoredFileName,
    long SizeBytes,
    DateTime UploadedAtUtc);

public sealed class UploadConflictException : Exception
{
    public UploadConflictException(string message) : base(message)
    {
    }
}

public sealed class BackupFileStore
{
    private const string DatabaseFileName = "uploads.db";
    private readonly string _storageRoot;
    private readonly string _temporaryDirectory;
    private readonly string _connectionString;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public BackupFileStore(string storageRoot, TimeProvider? timeProvider = null)
    {
        _storageRoot = Path.GetFullPath(storageRoot);
        _temporaryDirectory = Path.Combine(_storageRoot, ".tmp");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_storageRoot, DatabaseFileName),
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 10,
            Pooling = true
        }.ToString();
        _time = timeProvider ?? TimeProvider.System;
    }

    public string StorageRoot => _storageRoot;

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var rootExisted = Directory.Exists(_storageRoot);
        var tempExisted = Directory.Exists(_temporaryDirectory);
        Directory.CreateDirectory(_storageRoot);
        Directory.CreateDirectory(_temporaryDirectory);
        if (!rootExisted)
        {
            TrySetUnixMode(_storageRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        if (!tempExisted)
        {
            TrySetUnixMode(_temporaryDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using (var setup = connection.CreateCommand())
        {
            setup.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA busy_timeout = 10000;
                CREATE TABLE IF NOT EXISTS Uploads (
                    Instance TEXT NOT NULL,
                    BackupId TEXT NOT NULL,
                    Sha256 TEXT NOT NULL,
                    OriginalFileName TEXT NOT NULL,
                    StoredFileName TEXT NOT NULL COLLATE NOCASE,
                    SizeBytes INTEGER NOT NULL,
                    UploadedAtUtc TEXT NOT NULL,
                    PRIMARY KEY (Instance, BackupId)
                );
                CREATE UNIQUE INDEX IF NOT EXISTS UX_Uploads_StoredName
                    ON Uploads(Instance, StoredFileName);
                """;
            await setup.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var cutoff = _time.GetUtcNow().UtcDateTime.AddHours(-24);
        try
        {
            foreach (var file in Directory.EnumerateFiles(_temporaryDirectory, "*.partial", SearchOption.TopDirectoryOnly))
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    File.Delete(file);
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public string CreateTemporaryPath()
    {
        Directory.CreateDirectory(_temporaryDirectory);
        return Path.Combine(_temporaryDirectory, Guid.NewGuid().ToString("N") + ".partial");
    }

    public async Task<StoredUpload?> FindAsync(string instance, Guid backupId, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Instance, BackupId, Sha256, OriginalFileName, StoredFileName, SizeBytes, UploadedAtUtc
            FROM Uploads
            WHERE Instance = $instance AND BackupId = $backupId;
            """;
        command.Parameters.AddWithValue("$instance", instance);
        command.Parameters.AddWithValue("$backupId", backupId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return ReadUpload(reader);
    }

    public async Task<(StoredUpload Upload, bool AlreadyExisted)> CommitAsync(
        string instance,
        Guid backupId,
        string desiredFileName,
        string sha256,
        long sizeBytes,
        string temporaryPath,
        CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var existing = await FindAsync(instance, backupId, ct).ConfigureAwait(false);
            if (existing is not null)
            {
                if (!string.Equals(existing.Sha256, sha256, StringComparison.OrdinalIgnoreCase) ||
                    existing.SizeBytes != sizeBytes)
                {
                    throw new UploadConflictException(
                        "ID backup sudah tersimpan dengan isi file yang berbeda.");
                }

                TryDelete(temporaryPath);
                return (existing, true);
            }

            var instanceDirectory = Path.Combine(_storageRoot, instance);
            var instanceExisted = Directory.Exists(instanceDirectory);
            Directory.CreateDirectory(instanceDirectory);
            if (!instanceExisted)
            {
                TrySetUnixMode(instanceDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var storedFileName = await ChooseStoredFileNameAsync(instance, instanceDirectory, desiredFileName, backupId, ct)
                .ConfigureAwait(false);
            var finalPath = Path.Combine(instanceDirectory, storedFileName);
            EnsureInside(instanceDirectory, finalPath);

            try
            {
                File.Move(temporaryPath, finalPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(finalPath))
            {
                storedFileName = AddSuffix(desiredFileName, backupId.ToString("N"));
                finalPath = Path.Combine(instanceDirectory, storedFileName);
                EnsureInside(instanceDirectory, finalPath);
                File.Move(temporaryPath, finalPath, overwrite: false);
            }

            TrySetUnixMode(finalPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            var uploadedAt = _time.GetUtcNow().UtcDateTime;
            try
            {
                await InsertAsync(
                    new StoredUpload(instance, backupId, sha256, desiredFileName, storedFileName, sizeBytes, uploadedAt),
                    ct).ConfigureAwait(false);
            }
            catch
            {
                TryDelete(finalPath);
                throw;
            }

            return (new StoredUpload(instance, backupId, sha256, desiredFileName, storedFileName, sizeBytes, uploadedAt), false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public static void TryDelete(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private async Task<string> ChooseStoredFileNameAsync(
        string instance,
        string instanceDirectory,
        string desiredFileName,
        Guid backupId,
        CancellationToken ct)
    {
        if (!await NameExistsAsync(instance, instanceDirectory, desiredFileName, ct).ConfigureAwait(false))
        {
            return desiredFileName;
        }

        var shortSuffix = AddSuffix(desiredFileName, backupId.ToString("N")[..8]);
        if (!await NameExistsAsync(instance, instanceDirectory, shortSuffix, ct).ConfigureAwait(false))
        {
            return shortSuffix;
        }

        var fullSuffix = AddSuffix(desiredFileName, backupId.ToString("N"));
        if (!await NameExistsAsync(instance, instanceDirectory, fullSuffix, ct).ConfigureAwait(false))
        {
            return fullSuffix;
        }

        throw new UploadConflictException("Nama file tujuan sudah digunakan.");
    }

    private async Task<bool> NameExistsAsync(string instance, string instanceDirectory, string fileName, CancellationToken ct)
    {
        if (File.Exists(Path.Combine(instanceDirectory, fileName)))
        {
            return true;
        }

        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 1 FROM Uploads
            WHERE Instance = $instance AND StoredFileName = $fileName COLLATE NOCASE
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$instance", instance);
        command.Parameters.AddWithValue("$fileName", fileName);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
    }

    private async Task InsertAsync(StoredUpload upload, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Uploads
                (Instance, BackupId, Sha256, OriginalFileName, StoredFileName, SizeBytes, UploadedAtUtc)
            VALUES
                ($instance, $backupId, $sha256, $originalFileName, $storedFileName, $sizeBytes, $uploadedAtUtc);
            """;
        command.Parameters.AddWithValue("$instance", upload.Instance);
        command.Parameters.AddWithValue("$backupId", upload.BackupId.ToString("D"));
        command.Parameters.AddWithValue("$sha256", upload.Sha256);
        command.Parameters.AddWithValue("$originalFileName", upload.OriginalFileName);
        command.Parameters.AddWithValue("$storedFileName", upload.StoredFileName);
        command.Parameters.AddWithValue("$sizeBytes", upload.SizeBytes);
        command.Parameters.AddWithValue("$uploadedAtUtc", upload.UploadedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }

    private static StoredUpload ReadUpload(SqliteDataReader reader)
        => new(
            reader.GetString(0),
            Guid.Parse(reader.GetString(1), CultureInfo.InvariantCulture),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetInt64(5),
            DateTime.Parse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));

    private static string AddSuffix(string fileName, string suffix)
    {
        var extension = Path.GetExtension(fileName);
        var stem = extension.Length > 0 ? fileName[..^extension.Length] : fileName;
        return $"{stem}-{suffix}{extension}";
    }

    private static void EnsureInside(string directory, string path)
    {
        var root = Path.GetFullPath(directory);
        var candidate = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(root, candidate);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            throw new InvalidOperationException("Path file berada di luar folder instance.");
        }
    }

    private static void TrySetUnixMode(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, mode);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
        }
    }
}
