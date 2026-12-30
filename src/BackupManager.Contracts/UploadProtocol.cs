using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BackupManager.Contracts;

public static partial class UploadProtocol
{
    public const string BackupsPath = "/api/v1/backups";
    public const string HealthPath = "/health";
    public const string ApiKeyHeader = "X-Api-Key";
    public const string InstanceHeader = "X-Instance-Name";
    public const string MetadataField = "metadata";
    public const string FileField = "file";
    public const int MaxMetadataBytes = 64 * 1024;
    public const int MaxFileNameLength = 200;
    public const int MaxInstanceNameLength = 64;
    public const long DefaultMaxUploadBytes = 2048L * 1024 * 1024;

    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web);

    public static bool TryNormalizeInstanceName(string? value, out string normalized)
    {
        normalized = string.Empty;
        var candidate = value?.Trim();
        if (string.IsNullOrEmpty(candidate) || candidate.Length > MaxInstanceNameLength)
        {
            return false;
        }

        if (!InstanceNameRegex().IsMatch(candidate))
        {
            return false;
        }

        normalized = candidate.ToUpperInvariant();
        return true;
    }

    public static string NormalizeInstanceName(string value)
    {
        if (!TryNormalizeInstanceName(value, out var normalized))
        {
            throw new ArgumentException(
                "Nama instance hanya boleh berisi huruf, angka, dan garis bawah (maksimal 64 karakter).",
                nameof(value));
        }

        return normalized;
    }

    public static bool TryValidateFileName(string? fileName, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(fileName))
        {
            error = "Nama file wajib diisi.";
            return false;
        }

        if (fileName.Length > MaxFileNameLength)
        {
            error = $"Nama file maksimal {MaxFileNameLength} karakter.";
            return false;
        }

        if (fileName is "." or ".." || fileName.EndsWith(' ') || fileName.EndsWith('.'))
        {
            error = "Nama file tidak valid.";
            return false;
        }

        if (fileName.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 ||
            fileName.Any(char.IsControl))
        {
            error = "Nama file mengandung karakter yang tidak diizinkan.";
            return false;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        if (ReservedWindowsNames.Contains(stem))
        {
            error = "Nama file memakai nama yang dicadangkan sistem operasi.";
            return false;
        }

        return true;
    }

    public static bool IsValidSha256Hex(string? value)
        => value is { Length: 64 } && value.All(c => Uri.IsHexDigit(c));

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    [GeneratedRegex("^[A-Za-z0-9_]+$", RegexOptions.CultureInvariant)]
    private static partial Regex InstanceNameRegex();
}

public sealed record BackupUploadMetadata(
    Guid BackupId,
    Guid ProfileId,
    string ProfileName,
    string FileName,
    DateTimeOffset BackupCreatedAtUtc,
    long SizeBytes,
    string Sha256);

public sealed record BackupUploadResponse(
    Guid BackupId,
    string FileName,
    long SizeBytes,
    string Sha256,
    bool AlreadyExisted);

public sealed record ApiErrorResponse(string Error);

public static class UploadFormat
{
    public static string FormatSha256(byte[] hash)
        => Convert.ToHexString(hash).ToLower(CultureInfo.InvariantCulture);
}
