using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using BackupManager.Contracts;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace BackupManager.WebApi;

public sealed class BackupUploadEndpoint
{
    private readonly WebApiConfiguration _configuration;
    private readonly BackupFileStore _store;
    private readonly ILogger<BackupUploadEndpoint> _logger;

    public BackupUploadEndpoint(
        WebApiConfiguration configuration,
        BackupFileStore store,
        ILogger<BackupUploadEndpoint> logger)
    {
        _configuration = configuration;
        _store = store;
        _logger = logger;
    }

    public async Task HandleAsync(HttpContext context, CancellationToken ct)
    {
        var instanceHeader = context.Request.Headers[UploadProtocol.InstanceHeader].ToString();
        var apiKey = context.Request.Headers[UploadProtocol.ApiKeyHeader].ToString();
        if (!UploadProtocol.TryNormalizeInstanceName(instanceHeader, out var instance) ||
            !_configuration.Keys.IsAuthorized(instance, apiKey))
        {
            _logger.LogWarning("Upload ditolak karena autentikasi gagal. Instance={Instance} RemoteIp={RemoteIp}",
                instanceHeader.Length <= UploadProtocol.MaxInstanceNameLength ? instanceHeader.Trim() : "(tidak valid)",
                context.Connection.RemoteIpAddress?.ToString() ?? "-");
            await WriteErrorAsync(context, StatusCodes.Status401Unauthorized, "Autentikasi gagal.", ct).ConfigureAwait(false);
            return;
        }

        if (context.Request.ContentLength is { } contentLength &&
            contentLength > _configuration.MaxRequestBodyBytes)
        {
            await WriteErrorAsync(context, StatusCodes.Status413PayloadTooLarge, "Ukuran upload melebihi batas.", ct).ConfigureAwait(false);
            return;
        }

        if (!TryGetBoundary(context.Request.ContentType, out var boundary))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Content-Type harus multipart/form-data dengan boundary.", ct).ConfigureAwait(false);
            return;
        }

        var temporaryPath = _store.CreateTemporaryPath();
        var committed = false;
        try
        {
            var reader = new MultipartReader(boundary, context.Request.Body);
            var metadata = await ReadMetadataAsync(reader, ct).ConfigureAwait(false);
            if (metadata is null)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Bagian metadata harus dikirim sebelum file.", ct).ConfigureAwait(false);
                return;
            }

            var validationError = ValidateMetadata(metadata);
            if (validationError is not null)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, validationError, ct).ConfigureAwait(false);
                return;
            }

            var fileSection = await reader.ReadNextSectionAsync(ct).ConfigureAwait(false);
            if (fileSection is null || !TryGetSectionName(fileSection.ContentDisposition, out var sectionName) ||
                !string.Equals(sectionName, UploadProtocol.FileField, StringComparison.Ordinal))
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Bagian file tidak ditemukan.", ct).ConfigureAwait(false);
                return;
            }

            var (size, sha256) = await WriteFileSectionAsync(fileSection, metadata, temporaryPath, ct).ConfigureAwait(false);
            if (size != metadata.SizeBytes)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Ukuran file tidak sesuai dengan metadata.", ct).ConfigureAwait(false);
                return;
            }

            if (!string.Equals(sha256, metadata.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Checksum SHA-256 file tidak cocok.", ct).ConfigureAwait(false);
                return;
            }

            if (await reader.ReadNextSectionAsync(ct).ConfigureAwait(false) is not null)
            {
                await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Upload hanya boleh berisi metadata dan satu file.", ct).ConfigureAwait(false);
                return;
            }

            var (stored, alreadyExisted) = await _store.CommitAsync(
                instance,
                metadata.BackupId,
                metadata.FileName,
                sha256,
                size,
                temporaryPath,
                ct).ConfigureAwait(false);
            committed = true;

            var response = new BackupUploadResponse(
                stored.BackupId,
                stored.StoredFileName,
                stored.SizeBytes,
                stored.Sha256,
                alreadyExisted);

            context.Response.StatusCode = alreadyExisted
                ? StatusCodes.Status200OK
                : StatusCodes.Status201Created;
            context.Response.ContentType = "application/json; charset=utf-8";
            if (alreadyExisted)
            {
                context.Response.Headers["X-DBackup-Upload-Status"] = "existing";
            }

            await JsonSerializer.SerializeAsync(context.Response.Body, response, UploadProtocol.JsonOptions, ct).ConfigureAwait(false);
            _logger.LogInformation(
                "Upload backup selesai. Instance={Instance} BackupId={BackupId} FileName={FileName} SizeBytes={Size} AlreadyExisted={AlreadyExisted}",
                instance, stored.BackupId, stored.StoredFileName, stored.SizeBytes, alreadyExisted);
        }
        catch (BadUploadException ex)
        {
            await WriteErrorAsync(context, ex.StatusCode, ex.Message, ct).ConfigureAwait(false);
        }
        catch (UploadConflictException ex)
        {
            await WriteErrorAsync(context, StatusCodes.Status409Conflict, ex.Message, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Upload backup gagal karena kesalahan internal. Instance={Instance}", instance);
            await WriteErrorAsync(context, StatusCodes.Status500InternalServerError, "Upload gagal karena kesalahan internal server.", ct).ConfigureAwait(false);
        }
        finally
        {
            if (!committed)
            {
                BackupFileStore.TryDelete(temporaryPath);
            }
        }
    }

    private async Task<BackupUploadMetadata?> ReadMetadataAsync(MultipartReader reader, CancellationToken ct)
    {
        var section = await reader.ReadNextSectionAsync(ct).ConfigureAwait(false);
        if (section is null || !TryGetSectionName(section.ContentDisposition, out var name) ||
            !string.Equals(name, UploadProtocol.MetadataField, StringComparison.Ordinal))
        {
            return null;
        }

        await using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await section.Body.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > UploadProtocol.MaxMetadataBytes)
            {
                throw new BadUploadException(StatusCodes.Status400BadRequest, "Metadata upload terlalu besar.");
            }

            buffer.Write(chunk, 0, read);
        }

        try
        {
            return JsonSerializer.Deserialize<BackupUploadMetadata>(buffer.ToArray(), UploadProtocol.JsonOptions);
        }
        catch (JsonException)
        {
            throw new BadUploadException(StatusCodes.Status400BadRequest, "Metadata upload bukan JSON yang valid.");
        }
    }

    private async Task<(long SizeBytes, string Sha256)> WriteFileSectionAsync(
        MultipartSection section,
        BackupUploadMetadata metadata,
        string temporaryPath,
        CancellationToken ct)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        long total = 0;
        try
        {
            await using var output = new FileStream(temporaryPath, options);
            while (true)
            {
                var read = await section.Body.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > _configuration.MaxUploadBytes)
                {
                    throw new BadUploadException(
                        StatusCodes.Status413PayloadTooLarge,
                        "Ukuran file melebihi batas upload server.");
                }

                if (total > metadata.SizeBytes)
                {
                    break;
                }

                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return (total, UploadFormat.FormatSha256(hash.GetHashAndReset()));
    }

    private static string? ValidateMetadata(BackupUploadMetadata metadata)
    {
        if (metadata.BackupId == Guid.Empty)
        {
            return "ID backup wajib diisi.";
        }

        if (metadata.ProfileId == Guid.Empty)
        {
            return "ID profil wajib diisi.";
        }

        if (string.IsNullOrWhiteSpace(metadata.ProfileName) || metadata.ProfileName.Length > 300)
        {
            return "Nama profil tidak valid.";
        }

        if (metadata.BackupCreatedAtUtc == default)
        {
            return "Waktu backup wajib diisi.";
        }

        if (metadata.SizeBytes <= 0)
        {
            return "Ukuran file tidak valid.";
        }

        if (!UploadProtocol.TryValidateFileName(metadata.FileName, out var fileNameError))
        {
            return fileNameError ?? "Nama file tidak valid.";
        }

        if (!UploadProtocol.IsValidSha256Hex(metadata.Sha256))
        {
            return "Checksum SHA-256 tidak valid.";
        }

        return null;
    }

    private static bool TryGetBoundary(string? contentType, out string boundary)
    {
        boundary = string.Empty;
        if (!MediaTypeHeaderValue.TryParse(contentType, out var mediaType) ||
            !mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase) ||
            !mediaType.Boundary.HasValue)
        {
            return false;
        }

        boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value ?? string.Empty;
        return boundary.Length is > 0 and <= 200;
    }

    private static bool TryGetSectionName(string? contentDisposition, out string name)
    {
        name = string.Empty;
        if (!ContentDispositionHeaderValue.TryParse(contentDisposition, out var disposition) ||
            !disposition.Name.HasValue)
        {
            return false;
        }

        name = HeaderUtilities.RemoveQuotes(disposition.Name).Value ?? string.Empty;
        return name.Length > 0;
    }

    private static async Task WriteErrorAsync(HttpContext context, int statusCode, string message, CancellationToken ct)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        await JsonSerializer.SerializeAsync(
            context.Response.Body,
            new ApiErrorResponse(message),
            UploadProtocol.JsonOptions,
            ct).ConfigureAwait(false);
    }

    private sealed class BadUploadException : Exception
    {
        public BadUploadException(int statusCode, string message) : base(message)
        {
            StatusCode = statusCode;
        }

        public int StatusCode { get; }
    }
}
