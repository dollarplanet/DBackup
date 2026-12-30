using System.Globalization;
using System.Text;

namespace BackupManager.Domain;

public static class FileNamePattern
{
    public const string DefaultPattern = "{profile}_{timestamp}_{id}.sql";

    private static readonly string[] Tokens = ["profile", "database", "timestamp", "datetime", "id"];

    public static IReadOnlyList<string> Validate(string? pattern, out string? error)
    {
        var errors = new List<string>();
        error = null;

        if (string.IsNullOrWhiteSpace(pattern))
        {
            error = "Pola nama file wajib diisi.";
            return errors;
        }

        if (pattern.Length > 200)
        {
            errors.Add("Pola nama file maksimal 200 karakter.");
        }

        if (!pattern.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("Pola nama file harus berakhiran .sql.");
        }

        if (pattern.Contains('/') || pattern.Contains('\\') || pattern.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            errors.Add("Pola nama file tidak boleh mengandung pemisah direktori atau karakter yang tidak valid.");
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        var i = 0;
        var literal = new StringBuilder();
        while (i < pattern.Length)
        {
            var c = pattern[i];
            if (c == '{')
            {
                var close = pattern.IndexOf('}', i + 1);
                if (close < 0)
                {
                    errors.Add("Pola nama file memiliki tanda '{' yang tidak ditutup.");
                    break;
                }

                var token = pattern.Substring(i + 1, close - i - 1);
                if (!Tokens.Contains(token, StringComparer.Ordinal))
                {
                    errors.Add($"Token '{{{token}}}' tidak dikenal. Token yang tersedia: {{profile}}, {{database}}, {{timestamp}}, {{datetime}}, {{id}}.");
                }

                i = close + 1;
                continue;
            }

            if (c == '}')
            {
                errors.Add("Pola nama file memiliki tanda '}' tanpa pasangan.");
                i++;
                continue;
            }

            literal.Append(c);
            i++;
        }

        if (literal.ToString().IndexOfAny(invalidChars) >= 0)
        {
            errors.Add("Pola nama file mengandung karakter yang tidak valid.");
        }

        error = errors.Count > 0 ? string.Join(" ", errors) : null;
        return errors;
    }

    public static string Render(string pattern, string profileName, string databaseName, DateTime timestampUtc, Guid runId)
    {
        var shortId = runId.ToString("N")[..4];
        var timestamp = timestampUtc.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var localDateTime = timestampUtc.ToLocalTime().ToString("yyyyMMdd_HHmm", CultureInfo.InvariantCulture);

        var result = pattern
            .Replace("{profile}", Sanitize(profileName), StringComparison.Ordinal)
            .Replace("{database}", Sanitize(databaseName), StringComparison.Ordinal)
            .Replace("{timestamp}", timestamp, StringComparison.Ordinal)
            .Replace("{datetime}", localDateTime, StringComparison.Ordinal)
            .Replace("{id}", shortId, StringComparison.Ordinal);

        return result;
    }

    public static string ApplyCompression(string fileName, bool compress)
        => compress ? fileName + ".gz" : fileName;

    public static string Sanitize(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(value.Length);
        foreach (var c in value.Trim())
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c) || invalid.Contains(c) || c == '/' || c == '\\' || c == ':')
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(c);
            }
        }

        var sanitized = sb.ToString().Trim('.');
        return string.IsNullOrEmpty(sanitized) ? "profile" : sanitized;
    }
}
