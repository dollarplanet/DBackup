using System.Text;

namespace BackupManager.WebApi;

public static class DotEnvFile
{
    public static IReadOnlyDictionary<string, string> Parse(string content)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            if (trimmed.StartsWith("export ", StringComparison.Ordinal))
            {
                trimmed = trimmed["export ".Length..].TrimStart();
            }

            var separator = trimmed.IndexOf('=');
            if (separator <= 0)
            {
                throw new FormatException($"Baris .env tidak valid: '{line}'.");
            }

            var key = trimmed[..separator].Trim();
            if (!IsValidName(key))
            {
                throw new FormatException($"Nama variabel .env tidak valid: '{key}'.");
            }

            var raw = trimmed[(separator + 1)..].TrimStart();
            values[key] = ParseValue(raw);
        }

        return values;
    }

    public static IReadOnlyDictionary<string, string> ParseFile(string path)
        => Parse(File.ReadAllText(path, Encoding.UTF8));

    private static string ParseValue(string raw)
    {
        if (raw.Length == 0)
        {
            return string.Empty;
        }

        if (raw[0] == '"')
        {
            var value = new StringBuilder(raw.Length);
            for (var i = 1; i < raw.Length; i++)
            {
                var c = raw[i];
                if (c == '\\' && i + 1 < raw.Length)
                {
                    var next = raw[++i];
                    value.Append(next switch
                    {
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        '"' => '"',
                        '\\' => '\\',
                        _ => next
                    });
                    continue;
                }

                if (c == '"')
                {
                    EnsureOnlyCommentAfter(raw, i + 1);
                    return value.ToString();
                }

                value.Append(c);
            }

            throw new FormatException("Nilai .env dengan tanda kutip ganda tidak ditutup.");
        }

        if (raw[0] == '\'')
        {
            var end = raw.IndexOf('\'', 1);
            if (end < 0)
            {
                throw new FormatException("Nilai .env dengan tanda kutip tunggal tidak ditutup.");
            }

            EnsureOnlyCommentAfter(raw, end + 1);
            return raw[1..end];
        }

        var comment = raw.IndexOf(" #", StringComparison.Ordinal);
        return (comment >= 0 ? raw[..comment] : raw).TrimEnd();
    }

    private static void EnsureOnlyCommentAfter(string raw, int index)
    {
        var tail = raw[index..].Trim();
        if (tail.Length > 0 && !tail.StartsWith('#'))
        {
            throw new FormatException("Nilai .env memiliki karakter tambahan setelah tanda kutip penutup.");
        }
    }

    private static bool IsValidName(string name)
        => name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
}
