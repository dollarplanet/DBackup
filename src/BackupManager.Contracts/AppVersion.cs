using System.Reflection;

namespace BackupManager.Contracts;

public static class AppVersion
{
    public static string GetDisplayVersion(Assembly assembly)
    {
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return Format(informational)
            ?? Format(assembly.GetName().Version?.ToString())
            ?? "0.0.0";
    }

    public static string? Format(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        var metadataIndex = trimmed.IndexOf('+');
        if (metadataIndex >= 0)
        {
            trimmed = trimmed[..metadataIndex];
        }

        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }
}
