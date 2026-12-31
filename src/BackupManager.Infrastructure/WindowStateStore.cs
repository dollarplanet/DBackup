using System.Text;
using System.Text.Json;
using BackupManager.Application;
using Microsoft.Extensions.Logging;

namespace BackupManager.Infrastructure;

public sealed record WindowPlacement(double Width, double Height, bool IsMaximized);

public sealed class WindowStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _filePath;
    private readonly ILogger<WindowStateStore> _logger;

    public WindowStateStore(IAppPaths paths, ILogger<WindowStateStore> logger)
    {
        _filePath = Path.Combine(paths.AppDataDirectory, "window-state.json");
        _logger = logger;
    }

    public WindowPlacement? Load()
    {
        if (!File.Exists(_filePath))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(_filePath);
            var placement = JsonSerializer.Deserialize<WindowPlacement>(json, JsonOptions);
            if (placement is null || !IsValid(placement))
            {
                _logger.LogWarning("State ukuran window tidak valid; memakai ukuran default.");
                return null;
            }

            return placement;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gagal membaca state ukuran window; memakai ukuran default.");
            return null;
        }
    }

    public void Save(WindowPlacement placement)
    {
        if (!IsValid(placement))
        {
            _logger.LogWarning("State ukuran window tidak valid; tidak disimpan.");
            return;
        }

        var tempPath = _filePath + ".tmp";
        try
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(placement, JsonOptions);
            File.WriteAllText(tempPath, json, Encoding.UTF8);
            File.Move(tempPath, _filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gagal menyimpan state ukuran window.");
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best-effort cleanup only.
            }
        }
    }

    private static bool IsValid(WindowPlacement placement)
        => double.IsFinite(placement.Width) &&
           double.IsFinite(placement.Height) &&
           placement.Width > 0 &&
           placement.Height > 0;
}
