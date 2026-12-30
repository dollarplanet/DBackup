using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BackupManager.Application;
using BackupManager.Contracts;
using BackupManager.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BackupManager.UnitTests;

internal sealed class CapturingUploadHandler : HttpMessageHandler
{
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Responder { get; set; }
        = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));

    public int Calls { get; private set; }
    public Uri? RequestUri { get; private set; }
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? MetadataJson { get; private set; }
    public byte[]? FileBytes { get; private set; }
    public string? FileContentType { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        RequestUri = request.RequestUri;
        foreach (var header in request.Headers)
        {
            Headers[header.Key] = string.Join(",", header.Value);
        }

        if (request.Content is MultipartFormDataContent multipart)
        {
            foreach (var part in multipart)
            {
                var name = part.Headers.ContentDisposition?.Name?.Trim('"') ?? string.Empty;
                if (name == UploadProtocol.MetadataField)
                {
                    MetadataJson = await part.ReadAsStringAsync(cancellationToken);
                }
                else if (name == UploadProtocol.FileField)
                {
                    FileBytes = await part.ReadAsByteArrayAsync(cancellationToken);
                    FileContentType = part.Headers.ContentType?.MediaType;
                }
            }
        }

        return await Responder(request, cancellationToken);
    }
}

public class HttpCloudUploadClientTests
{
    private static CloudUploadRequest NewRequest(string filePath)
        => new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            "Billing Harian",
            filePath,
            new DateTime(2026, 12, 30, 9, 45, 0, DateTimeKind.Utc),
            new Uri("https://backup.example.test/api/v1/backups"),
            "VIOVERA",
            "api-key-rahasia");

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json)
        => new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    [Fact]
    public async Task UploadAsync_SendsAuthHeadersAndStreamsMetadataAndFile()
    {
        using var file = new TemporaryUploadFile("-- isi backup\n");
        var handler = new CapturingUploadHandler
        {
            Responder = (_, _) => Task.FromResult(JsonResponse(
                HttpStatusCode.Created,
                """{"backupId":"00000000-0000-0000-0000-000000000000","fileName":"billing.sql","sizeBytes":15,"sha256":"x","alreadyExisted":false}"""))
        };
        using var client = new HttpCloudUploadClient(NullLogger<HttpCloudUploadClient>.Instance, handler);
        var request = NewRequest(file.Path);

        var result = await client.UploadAsync(request, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(CloudUploadOutcome.Succeeded, result.Outcome);
        Assert.Equal("billing.sql", result.RemoteFileName);
        Assert.Equal("https://backup.example.test/api/v1/backups", handler.RequestUri!.ToString());
        Assert.Equal("api-key-rahasia", handler.Headers[UploadProtocol.ApiKeyHeader]);
        Assert.Equal("VIOVERA", handler.Headers[UploadProtocol.InstanceHeader]);
        Assert.NotNull(handler.MetadataJson);
        var metadata = JsonSerializer.Deserialize<BackupUploadMetadata>(handler.MetadataJson!, UploadProtocol.JsonOptions);
        Assert.NotNull(metadata);
        Assert.Equal(request.BackupId, metadata!.BackupId);
        Assert.Equal(request.ProfileId, metadata.ProfileId);
        Assert.Equal("Billing Harian", metadata.ProfileName);
        Assert.Equal("billing.sql", metadata.FileName);
        Assert.Equal(new FileInfo(file.Path).Length, metadata.SizeBytes);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(file.Path))).ToLowerInvariant(),
            metadata.Sha256);
        Assert.Equal(await File.ReadAllBytesAsync(file.Path), handler.FileBytes);
        Assert.Equal("application/octet-stream", handler.FileContentType);
    }

    [Fact]
    public async Task UploadAsync_Http200_IsTreatedAsAlreadyExisted()
    {
        using var file = new TemporaryUploadFile();
        var handler = new CapturingUploadHandler
        {
            Responder = (_, _) => Task.FromResult(JsonResponse(
                HttpStatusCode.OK,
                """{"fileName":"billing-a1b2c3d4.sql","alreadyExisted":true}"""))
        };
        using var client = new HttpCloudUploadClient(NullLogger<HttpCloudUploadClient>.Instance, handler);

        var result = await client.UploadAsync(NewRequest(file.Path), CancellationToken.None);

        Assert.Equal(CloudUploadOutcome.AlreadyExisted, result.Outcome);
        Assert.Equal("billing-a1b2c3d4.sql", result.RemoteFileName);
    }

    [Fact]
    public async Task UploadAsync_Unauthorized_IsPermanentAndDoesNotExposeKey()
    {
        using var file = new TemporaryUploadFile();
        var handler = new CapturingUploadHandler
        {
            Responder = (_, _) => Task.FromResult(JsonResponse(
                HttpStatusCode.Unauthorized,
                """{"error":"Autentikasi gagal."}"""))
        };
        using var client = new HttpCloudUploadClient(NullLogger<HttpCloudUploadClient>.Instance, handler);

        var result = await client.UploadAsync(NewRequest(file.Path), CancellationToken.None);

        Assert.Equal(CloudUploadOutcome.PermanentFailure, result.Outcome);
        Assert.Equal(CloudUploadErrorCodes.AuthenticationFailed, result.ErrorCode);
        Assert.DoesNotContain("api-key-rahasia", result.SafeMessage);
        Assert.DoesNotContain("api-key-rahasia", result.ToString());
    }

    [Fact]
    public async Task UploadAsync_ServiceUnavailable_IsTransientAndUsesServerMessage()
    {
        using var file = new TemporaryUploadFile();
        var handler = new CapturingUploadHandler
        {
            Responder = (_, _) => Task.FromResult(JsonResponse(
                HttpStatusCode.ServiceUnavailable,
                """{"error":"Server sedang sibuk."}"""))
        };
        using var client = new HttpCloudUploadClient(NullLogger<HttpCloudUploadClient>.Instance, handler);

        var result = await client.UploadAsync(NewRequest(file.Path), CancellationToken.None);

        Assert.Equal(CloudUploadOutcome.TransientFailure, result.Outcome);
        Assert.Equal(CloudUploadErrorCodes.Server, result.ErrorCode);
        Assert.Equal("Server sedang sibuk.", result.SafeMessage);
    }

    [Fact]
    public async Task UploadAsync_Conflict_IsPermanent()
    {
        using var file = new TemporaryUploadFile();
        var handler = new CapturingUploadHandler
        {
            Responder = (_, _) => Task.FromResult(JsonResponse(
                HttpStatusCode.Conflict,
                """{"error":"ID backup sudah tersimpan dengan isi file yang berbeda."}"""))
        };
        using var client = new HttpCloudUploadClient(NullLogger<HttpCloudUploadClient>.Instance, handler);

        var result = await client.UploadAsync(NewRequest(file.Path), CancellationToken.None);

        Assert.Equal(CloudUploadOutcome.PermanentFailure, result.Outcome);
        Assert.Equal(CloudUploadErrorCodes.Conflict, result.ErrorCode);
    }

    [Fact]
    public async Task UploadAsync_Redirect_IsNotFollowedAndIsPermanent()
    {
        using var file = new TemporaryUploadFile();
        var handler = new CapturingUploadHandler
        {
            Responder = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
            {
                Headers = { Location = new Uri("https://evil.example.test/collect") }
            })
        };
        using var client = new HttpCloudUploadClient(NullLogger<HttpCloudUploadClient>.Instance, handler);

        var result = await client.UploadAsync(NewRequest(file.Path), CancellationToken.None);

        Assert.Equal(CloudUploadOutcome.PermanentFailure, result.Outcome);
        Assert.Equal(CloudUploadErrorCodes.Rejected, result.ErrorCode);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task UploadAsync_NetworkError_IsTransient()
    {
        using var file = new TemporaryUploadFile();
        var handler = new CapturingUploadHandler
        {
            Responder = (_, _) => throw new HttpRequestException("tidak dapat terhubung")
        };
        using var client = new HttpCloudUploadClient(NullLogger<HttpCloudUploadClient>.Instance, handler);

        var result = await client.UploadAsync(NewRequest(file.Path), CancellationToken.None);

        Assert.Equal(CloudUploadOutcome.TransientFailure, result.Outcome);
        Assert.Equal(CloudUploadErrorCodes.Network, result.ErrorCode);
    }

    [Fact]
    public async Task UploadAsync_MissingFile_IsPermanentWithoutSendingRequest()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"hilang-{Guid.NewGuid():N}.sql");
        var handler = new CapturingUploadHandler();
        using var client = new HttpCloudUploadClient(NullLogger<HttpCloudUploadClient>.Instance, handler);

        var result = await client.UploadAsync(NewRequest(missing), CancellationToken.None);

        Assert.Equal(CloudUploadOutcome.PermanentFailure, result.Outcome);
        Assert.Equal(CloudUploadErrorCodes.FileMissing, result.ErrorCode);
        Assert.Equal(0, handler.Calls);
    }
}
