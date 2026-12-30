using System.Text.RegularExpressions;

namespace BackupManager.Application;

public static partial class LogRedactor
{
    private const string Mask = "***";

    [GeneratedRegex(@"(?i)\b(password|passwd|pwd)\s*=\s*(""[^""]*""|'[^']*'|[^\s;]+)")]
    private static partial Regex PasswordPairRegex();

    [GeneratedRegex(@"(?i)\b(server|data source|host|user|username|uid|database|initial catalog)\s*=\s*([^;\s]+)")]
    private static partial Regex ConnectionPairRegex();

    [GeneratedRegex(@"(?i)\b(password|passwd|pwd)\s*:\s*\S+")]
    private static partial Regex PasswordColonRegex();

    [GeneratedRegex(@"([a-z][a-z0-9+.-]*://)([^/\s:@]+)(:[^/\s@]*)?@")]
    private static partial Regex UrlCredentialRegex();

    public static string Sanitize(string? text, IEnumerable<string?> sensitiveValues, int maxLength = 2000)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var result = text;
        foreach (var value in sensitiveValues)
        {
            if (!string.IsNullOrEmpty(value) && value.Length >= 3)
            {
                result = result.Replace(value, Mask, StringComparison.Ordinal);
                result = result.Replace(value.Replace("\\", "\\\\", StringComparison.Ordinal), Mask, StringComparison.Ordinal);
            }
        }

        result = UrlCredentialRegex().Replace(result, "$1" + Mask + "@");
        result = PasswordPairRegex().Replace(result, "$1=" + Mask);
        result = PasswordColonRegex().Replace(result, "$1: " + Mask);
        result = ConnectionPairRegex().Replace(result, "$1=" + Mask);

        result = result.Trim();
        if (result.Length > maxLength)
        {
            result = result[..maxLength] + "…[dipotong]";
        }

        return result;
    }
}
