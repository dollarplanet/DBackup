using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using BackupManager.Presentation;
using Microsoft.Extensions.Logging;

namespace BackupManager.App.Services;

public sealed class AvaloniaUiDispatcher : IUiDispatcher
{
    public void Post(Action action) => Dispatcher.UIThread.Post(action);
}

public sealed class TopLevelAccessor
{
    public TopLevel? TopLevel { get; set; }
}

public sealed class AvaloniaPlatformDialogService : IPlatformDialogService
{
    private readonly TopLevelAccessor _topLevelAccessor;
    private readonly ILogger<AvaloniaPlatformDialogService> _logger;

    public AvaloniaPlatformDialogService(TopLevelAccessor topLevelAccessor, ILogger<AvaloniaPlatformDialogService> logger)
    {
        _topLevelAccessor = topLevelAccessor;
        _logger = logger;
    }

    public async Task<string?> PickFolderAsync(string? startPath)
    {
        var topLevel = _topLevelAccessor.TopLevel;
        if (topLevel is null)
        {
            return null;
        }

        var options = new FolderPickerOpenOptions
        {
            Title = "Pilih Folder",
            AllowMultiple = false,
            SuggestedStartLocation = await TryGetFolderAsync(topLevel, startPath)
        };
        var result = await topLevel.StorageProvider.OpenFolderPickerAsync(options);
        return result.Count > 0 ? result[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickFileAsync(string title, string? startPath, bool executableOnly)
    {
        var topLevel = _topLevelAccessor.TopLevel;
        if (topLevel is null)
        {
            return null;
        }

        var options = new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = await TryGetFolderAsync(topLevel, startPath)
        };
        if (executableOnly)
        {
            options.FileTypeFilter =
            [
                new FilePickerFileType("Executable")
                {
                    Patterns = OperatingSystem.IsWindows() ? ["*.exe"] : ["*"]
                }
            ];
        }

        var result = await topLevel.StorageProvider.OpenFilePickerAsync(options);
        return result.Count > 0 ? result[0].TryGetLocalPath() : null;
    }

    public Task OpenFolderAsync(string? fileOrFolderPath)
    {
        if (string.IsNullOrWhiteSpace(fileOrFolderPath))
        {
            return Task.CompletedTask;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    UseShellExecute = true
                };
                if (File.Exists(fileOrFolderPath))
                {
                    startInfo.Arguments = $"/select,\"{fileOrFolderPath}\"";
                }
                else
                {
                    startInfo.Arguments = $"\"{fileOrFolderPath}\"";
                }

                Process.Start(startInfo);
            }
            else
            {
                var target = File.Exists(fileOrFolderPath)
                    ? Path.GetDirectoryName(fileOrFolderPath) ?? fileOrFolderPath
                    : fileOrFolderPath;
                if (!Directory.Exists(target))
                {
                    throw new DirectoryNotFoundException("Folder output tidak ditemukan.");
                }

                var startInfo = new ProcessStartInfo
                {
                    FileName = "xdg-open",
                    UseShellExecute = false
                };
                startInfo.ArgumentList.Add(target);
                Process.Start(startInfo);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gagal membuka folder output.");
            throw;
        }

        return Task.CompletedTask;
    }

    public async Task CopyTextAsync(string text)
    {
        var clipboard = _topLevelAccessor.TopLevel?.Clipboard;
        if (clipboard is not null)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    private static async Task<IStorageFolder?> TryGetFolderAsync(TopLevel topLevel, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var directory = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                return null;
            }

            var uri = new Uri(Path.GetFullPath(directory));
            return await topLevel.StorageProvider.TryGetFolderFromPathAsync(uri);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }
}
