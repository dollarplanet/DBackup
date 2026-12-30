using System.Globalization;
using BackupManager.Contracts;

namespace BackupManager.WebApi;

public sealed record WebApiConfiguration(
    InstanceKeyRegistry Keys,
    string StorageRoot,
    long MaxUploadBytes)
{
    public const string EnvFileOverride = "DBACKUP_ENV_FILE";
    private const int MultipartOverheadBytes = 1024 * 1024;

    public long MaxRequestBodyBytes => MaxUploadBytes + MultipartOverheadBytes;

    public static WebApiConfiguration Load(string contentRoot)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string value)
            {
                environment[key] = value;
            }
        }

        var envPath = ResolveEnvPath(contentRoot, environment);
        IReadOnlyDictionary<string, string> fileVariables = new Dictionary<string, string>();
        if (envPath is not null)
        {
            fileVariables = DotEnvFile.ParseFile(envPath);
        }

        return FromVariables(fileVariables, environment, contentRoot, envPath);
    }

    public static WebApiConfiguration FromVariables(
        IReadOnlyDictionary<string, string> fileVariables,
        IReadOnlyDictionary<string, string> environment,
        string contentRoot,
        string? envPath = null)
    {
        var keys = InstanceKeyRegistry.FromDotEnv(fileVariables);

        var storageValue = GetSetting("STORAGE_ROOT", fileVariables, environment);
        if (string.IsNullOrWhiteSpace(storageValue))
        {
            throw new InvalidOperationException(
                "STORAGE_ROOT wajib diisi di .env Web API atau environment variable.");
        }

        var storageRoot = Path.GetFullPath(
            Path.IsPathRooted(storageValue) ? storageValue : Path.Combine(contentRoot, storageValue));

        var maxUploadMbText = GetSetting("MAX_UPLOAD_MB", fileVariables, environment);
        long maxUploadBytes = UploadProtocol.DefaultMaxUploadBytes;
        if (!string.IsNullOrWhiteSpace(maxUploadMbText))
        {
            if (!long.TryParse(maxUploadMbText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxMb) ||
                maxMb is < 1 or > 102400)
            {
                throw new InvalidOperationException("MAX_UPLOAD_MB harus berupa bilangan bulat 1–102400.");
            }

            maxUploadBytes = checked(maxMb * 1024 * 1024);
        }

        return new WebApiConfiguration(keys, storageRoot, maxUploadBytes);
    }

    private static string? ResolveEnvPath(string contentRoot, IReadOnlyDictionary<string, string> environment)
    {
        if (environment.TryGetValue(EnvFileOverride, out var configured) && !string.IsNullOrWhiteSpace(configured))
        {
            var fullPath = Path.GetFullPath(configured);
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException($"File .env yang ditentukan lewat {EnvFileOverride} tidak ditemukan.", fullPath);
            }

            return fullPath;
        }

        var contentRootPath = Path.Combine(contentRoot, ".env");
        if (File.Exists(contentRootPath))
        {
            return contentRootPath;
        }

        var currentPath = Path.Combine(Directory.GetCurrentDirectory(), ".env");
        return File.Exists(currentPath) ? currentPath : null;
    }

    private static string? GetSetting(
        string name,
        IReadOnlyDictionary<string, string> fileVariables,
        IReadOnlyDictionary<string, string> environment)
    {
        if (environment.TryGetValue(name, out var envValue) && !string.IsNullOrWhiteSpace(envValue))
        {
            return envValue;
        }

        return fileVariables.TryGetValue(name, out var fileValue) ? fileValue : null;
    }
}
