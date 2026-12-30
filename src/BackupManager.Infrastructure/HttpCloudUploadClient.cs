using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BackupManager.Application;
using BackupManager.Contracts;
using Microsoft.Extensions.Logging;

namespace BackupManager.Infrastructure;

public sealed class HttpCloudUploadClient : ICloudUploadClient, IDisposable
{
    private const int MaxResponseBytes = 64 * 1024;
    private static readonly TimeSpan UploadTimeout = TimeSpan.FromHours(1);
    private readonly HttpClient _http;
    private readonly ILogger<HttpCloudUploadClient> _logger;

    public HttpCloudUploadClient(ILogger<HttpCloudUploadClient> logger, HttpMessageHandler? handler = null)
    {
        _logger = logger;
        handler ??= new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        };
        _http = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public async Task<CloudUploadResult> UploadAsync(CloudUploadRequest request, CancellationToken ct)
    {
        var fileName = Path.GetFileName(request.FilePath);
        if (!UploadProtocol.TryValidateFileName(fileName, out var fileNameError))
        {
            return CloudUploadResult.Permanent(CloudUploadErrorCodes.FileUnreadable, fileNameError ?? "Nama file backup tidak valid.");
        }

        long size;
        string sha256;
        try
        {
            var info = new FileInfo(request.FilePath);
            if (!info.Exists)
            {
                return CloudUploadResult.Permanent(CloudUploadErrorCodes.FileMissing, "File backup tidak ditemukan di folder output.");
            }

            size = info.Length;
            await using var hashStream = new FileStream(
                request.FilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var hash = await SHA256.HashDataAsync(hashStream, ct).ConfigureAwait(false);
            sha256 = UploadFormat.FormatSha256(hash);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "File backup tidak dapat dibaca untuk upload. RunId={RunId}", request.BackupId);
            return CloudUploadResult.Permanent(
                CloudUploadErrorCodes.FileUnreadable,
                "File backup tidak dapat dibaca. Periksa izin dan ketersediaan file.");
        }

        var metadata = new BackupUploadMetadata(
            request.BackupId,
            request.ProfileId,
            request.ProfileName,
            fileName,
            new DateTimeOffset(DateTime.SpecifyKind(request.BackupCreatedAtUtc, DateTimeKind.Utc)),
            size,
            sha256);
        var metadataJson = JsonSerializer.Serialize(metadata, UploadProtocol.JsonOptions);

        int statusCode;
        string responseBody;
        try
        {
            using var form = new MultipartFormDataContent();
            using var metadataContent = new StringContent(metadataJson, Encoding.UTF8, "application/json");
            form.Add(metadataContent, UploadProtocol.MetadataField);

            await using var fileStream = new FileStream(
                request.FilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var fileContent = new StreamContent(fileStream, 128 * 1024);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(fileContent, UploadProtocol.FileField, fileName);

            using var message = new HttpRequestMessage(HttpMethod.Post, request.Endpoint)
            {
                Content = form
            };
            message.Headers.TryAddWithoutValidation(UploadProtocol.ApiKeyHeader, request.ApiKey);
            message.Headers.TryAddWithoutValidation(UploadProtocol.InstanceHeader, request.InstanceName);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(UploadTimeout);
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            statusCode = (int)response.StatusCode;
            responseBody = await ReadLimitedResponseAsync(response.Content, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Upload backup melewati batas waktu. RunId={RunId}", request.BackupId);
            return CloudUploadResult.Transient(
                CloudUploadErrorCodes.Timeout,
                "Upload melewati batas waktu. Akan dicoba ulang.");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("Upload backup gagal terhubung ke Web API. RunId={RunId} Error={ErrorType}",
                request.BackupId, ex.HttpRequestError);
            return CloudUploadResult.Transient(
                CloudUploadErrorCodes.Network,
                "Tidak dapat terhubung ke Web API. Periksa jaringan dan URL server.");
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(ex, "File backup tidak dapat diakses saat upload. RunId={RunId}", request.BackupId);
            return CloudUploadResult.Permanent(
                CloudUploadErrorCodes.FileUnreadable,
                "File backup tidak dapat dibaca. Periksa izin dan ketersediaan file.");
        }
        catch (IOException ex)
        {
            if (!File.Exists(request.FilePath))
            {
                return CloudUploadResult.Permanent(
                    CloudUploadErrorCodes.FileMissing,
                    "File backup tidak ditemukan lagi di folder output.");
            }

            _logger.LogWarning(ex, "Koneksi upload backup terputus. RunId={RunId}", request.BackupId);
            return CloudUploadResult.Transient(
                CloudUploadErrorCodes.Network,
                "Koneksi ke Web API terputus. Akan dicoba ulang.");
        }

        return InterpretResponse(request.BackupId, statusCode, responseBody);
    }

    public void Dispose() => _http.Dispose();

    private CloudUploadResult InterpretResponse(Guid backupId, int statusCode, string responseBody)
    {
        if (statusCode is >= 200 and < 300)
        {
            BackupUploadResponse? payload = null;
            try
            {
                payload = JsonSerializer.Deserialize<BackupUploadResponse>(responseBody, UploadProtocol.JsonOptions);
            }
            catch (JsonException)
            {
            }

            if (statusCode == (int)HttpStatusCode.OK)
            {
                return CloudUploadResult.AlreadyExists(payload?.FileName);
            }

            return CloudUploadResult.Success(payload?.FileName);
        }

        var serverMessage = TryReadServerMessage(responseBody);
        if (statusCode is (int)HttpStatusCode.Unauthorized or (int)HttpStatusCode.Forbidden)
        {
            _logger.LogWarning("Web API menolak autentikasi upload. BackupId={BackupId}", backupId);
            return CloudUploadResult.Permanent(
                CloudUploadErrorCodes.AuthenticationFailed,
                "Autentikasi ke Web API gagal. Periksa nama instance dan API key.");
        }

        if (statusCode == (int)HttpStatusCode.Conflict)
        {
            return CloudUploadResult.Permanent(
                CloudUploadErrorCodes.Conflict,
                serverMessage ?? "Web API menolak upload karena konflik data.");
        }

        if (statusCode is (int)HttpStatusCode.RequestTimeout or 429 or >= 500)
        {
            _logger.LogWarning("Web API mengalami gangguan sementara. BackupId={BackupId} StatusCode={StatusCode}",
                backupId, statusCode);
            return CloudUploadResult.Transient(
                CloudUploadErrorCodes.Server,
                serverMessage ?? "Web API mengalami gangguan sementara. Akan dicoba ulang.");
        }

        if (statusCode >= 300 && statusCode < 400)
        {
            return CloudUploadResult.Permanent(
                CloudUploadErrorCodes.Rejected,
                "URL Web API mengarahkan ke alamat lain. Periksa URL dasar; redirect tidak diikuti demi keamanan API key.");
        }

        _logger.LogWarning("Web API menolak upload. BackupId={BackupId} StatusCode={StatusCode}", backupId, statusCode);
        return CloudUploadResult.Permanent(
            CloudUploadErrorCodes.Rejected,
            serverMessage ?? $"Web API menolak upload (HTTP {statusCode}).");
    }

    private static string? TryReadServerMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            var error = JsonSerializer.Deserialize<ApiErrorResponse>(body, UploadProtocol.JsonOptions);
            if (!string.IsNullOrWhiteSpace(error?.Error))
            {
                return error.Error.Length <= 400 ? error.Error : error.Error[..400];
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private static async Task<string> ReadLimitedResponseAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > MaxResponseBytes)
            {
                break;
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
