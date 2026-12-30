using System.Net.Sockets;
using BackupManager.Application;
using BackupManager.Domain;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace BackupManager.Infrastructure;

public sealed class MySqlMetadataService : IMySqlMetadataService
{
    private readonly ILogger<MySqlMetadataService> _logger;

    public MySqlMetadataService(ILogger<MySqlMetadataService> logger)
    {
        _logger = logger;
    }

    public async Task<ConnectionTestResult> TestConnectionAsync(ConnectionRequest request, CancellationToken ct)
    {
        try
        {
            await using var connection = await OpenAsync(request, ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT VERSION();";
            var version = Convert.ToString(await command.ExecuteScalarAsync(ct).ConfigureAwait(false)) ?? "tidak diketahui";
            var flavor = version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase) ? "MariaDB" : "MySQL";
            return new ConnectionTestResult(true, $"Koneksi berhasil ke {flavor} {version}.", version, flavor);
        }
        catch (ConnectionOperationException ex)
        {
            return new ConnectionTestResult(false, ex.SafeMessage);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Tes koneksi gagal: {ExceptionType}", ex.GetType().Name);
            return new ConnectionTestResult(false, "Tes koneksi gagal karena kesalahan tak terduga.");
        }
    }

    public async Task<IReadOnlyList<string>> LoadBaseTablesAsync(ConnectionRequest request, CancellationToken ct)
    {
        try
        {
            await using var connection = await OpenAsync(request, ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT TABLE_NAME
                FROM information_schema.TABLES
                WHERE TABLE_SCHEMA = @database AND TABLE_TYPE = 'BASE TABLE'
                ORDER BY TABLE_NAME;
                """;
            command.Parameters.AddWithValue("@database", request.DatabaseName);
            var tables = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                tables.Add(reader.GetString(0));
            }

            return tables;
        }
        catch (ConnectionOperationException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw MapException(ex, "Gagal memuat daftar tabel dari database.");
        }
    }

    public async Task<IReadOnlyList<string>> FindMissingTablesAsync(
        ConnectionRequest request,
        IReadOnlyCollection<string> tables,
        CancellationToken ct)
    {
        if (tables.Count == 0)
        {
            return [];
        }

        try
        {
            await using var connection = await OpenAsync(request, ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            var parameterNames = new List<string>();
            var index = 0;
            foreach (var table in tables)
            {
                var name = $"@t{index++}";
                parameterNames.Add(name);
                command.Parameters.AddWithValue(name, table);
            }

            command.CommandText = $"""
                SELECT TABLE_NAME
                FROM information_schema.TABLES
                WHERE TABLE_SCHEMA = @database
                  AND TABLE_TYPE = 'BASE TABLE'
                  AND TABLE_NAME IN ({string.Join(", ", parameterNames)});
                """;
            command.Parameters.AddWithValue("@database", request.DatabaseName);

            var existing = new HashSet<string>(StringComparer.Ordinal);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                existing.Add(reader.GetString(0));
            }

            return tables.Where(t => !existing.Contains(t)).ToList();
        }
        catch (ConnectionOperationException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw MapException(ex, "Gagal memeriksa ketersediaan tabel di database.");
        }
    }

    private async Task<MySqlConnection> OpenAsync(ConnectionRequest request, CancellationToken ct)
    {
        if (request.TlsMode == TlsMode.Required && !string.IsNullOrWhiteSpace(request.TlsCaPath) && !File.Exists(request.TlsCaPath))
        {
            throw new ConnectionOperationException(ErrorCodes.DatabaseUnreachable, "File CA certificate (TLS) tidak ditemukan. Periksa path CA pada profil.");
        }

        var builder = new MySqlConnectionStringBuilder
        {
            Server = request.Host,
            Port = (uint)Math.Clamp(request.Port, 1, 65535),
            Database = request.DatabaseName,
            UserID = request.Username,
            Password = request.Password,
            ConnectionTimeout = (uint)Math.Clamp(request.ConnectTimeoutSeconds, 1, 300),
            DefaultCommandTimeout = (uint)Math.Clamp(request.ConnectTimeoutSeconds, 1, 300),
            SslMode = request.TlsMode switch
            {
                TlsMode.Disabled => MySqlSslMode.None,
                TlsMode.Preferred => MySqlSslMode.Preferred,
                _ => string.IsNullOrWhiteSpace(request.TlsCaPath) ? MySqlSslMode.Required : MySqlSslMode.VerifyCA
            },
            AllowUserVariables = false,
            ConvertZeroDateTime = false,
            Pooling = false
        };

        if (request.TlsMode == TlsMode.Required && !string.IsNullOrWhiteSpace(request.TlsCaPath))
        {
            builder.SslCa = request.TlsCaPath;
        }

        builder.PersistSecurityInfo = false;
        var connection = new MySqlConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            return connection;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw MapException(ex, "Tidak dapat terhubung ke server database.");
        }
    }

    private ConnectionOperationException MapException(Exception ex, string fallbackMessage)
    {
        if (ex is MySqlException mysqlException)
        {
            _logger.LogWarning("Operasi metadata MySQL gagal: Code={Code} Number={Number} Type={ExceptionType}",
                mysqlException.ErrorCode, mysqlException.Number, ex.GetType().Name);

            var safe = mysqlException.ErrorCode switch
            {
                MySqlErrorCode.AccessDenied => "Akses ditolak oleh server database. Periksa username dan password.",
                MySqlErrorCode.UnknownDatabase => "Database tidak ditemukan di server.",
                MySqlErrorCode.UnableToConnectToHost => "Tidak dapat terhubung ke server database. Periksa host, port, dan pastikan server berjalan.",
                _ => fallbackMessage
            };

            if (mysqlException.ErrorCode == MySqlErrorCode.UnableToConnectToHost ||
                mysqlException.ErrorCode == MySqlErrorCode.AccessDenied ||
                mysqlException.ErrorCode == MySqlErrorCode.UnknownDatabase ||
                mysqlException.Number is 0 or 2002 or 2003 or 2005 or 2026)
            {
                if (mysqlException.Message.Contains("SSL", StringComparison.OrdinalIgnoreCase) ||
                    mysqlException.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase))
                {
                    safe = "Koneksi TLS gagal. Periksa mode TLS dan file CA certificate.";
                }
                else if (mysqlException.Number is 0 or 2002 or 2003)
                {
                    safe = "Tidak dapat terhubung ke server database. Periksa host, port, TLS, dan pastikan server berjalan.";
                }
            }

            return new ConnectionOperationException(ErrorCodes.DatabaseUnreachable, safe, ex);
        }

        if (ex is TimeoutException or OperationCanceledException)
        {
            _logger.LogWarning("Operasi metadata MySQL timeout: {ExceptionType}", ex.GetType().Name);
            return new ConnectionOperationException(ErrorCodes.DatabaseUnreachable, "Waktu koneksi ke server database habis. Periksa jaringan dan timeout koneksi.", ex);
        }

        if (ex is SocketException or IOException or InvalidOperationException)
        {
            _logger.LogWarning("Operasi metadata MySQL gagal: {ExceptionType}", ex.GetType().Name);
            return new ConnectionOperationException(ErrorCodes.DatabaseUnreachable,
                "Tidak dapat terhubung ke server database. Periksa host, port, TLS, dan pastikan server berjalan.", ex);
        }

        _logger.LogWarning("Operasi metadata MySQL gagal: {ExceptionType}", ex.GetType().Name);
        return new ConnectionOperationException(ErrorCodes.DatabaseUnreachable, fallbackMessage, ex);
    }
}
