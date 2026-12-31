using System.Reflection;
using BackupManager.Application;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace BackupManager.Infrastructure;

public sealed class AutoStartService : IAutoStartService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "DBackup";

    private readonly ILogger<AutoStartService> _logger;
    private readonly string? _launchFilePath;
    private readonly string? _launchArgument;

    public AutoStartService(ILogger<AutoStartService> logger)
    {
        _logger = logger;
        var executablePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return;
        }

        var fullPath = Path.GetFullPath(executablePath);
        var fileName = Path.GetFileNameWithoutExtension(fullPath);
        if (fileName.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var entryAssembly = Assembly.GetEntryAssembly()?.Location;
            _launchFilePath = fullPath;
            _launchArgument = string.IsNullOrWhiteSpace(entryAssembly) ? null : Path.GetFullPath(entryAssembly);
            return;
        }

        _launchFilePath = fullPath;
    }

    public bool IsSupported => OperatingSystem.IsWindows();

    public string? UnsupportedReason => IsSupported ? null : "Mode Tray dan autostart hanya tersedia di Windows.";

    public Task<bool> IsEnabledAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsSupported)
        {
            return Task.FromResult(false);
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return Task.FromResult(key?.GetValue(RunValueName) is string value && !string.IsNullOrWhiteSpace(value));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gagal membaca status autostart.");
            throw new AutoStartException("Status autostart tidak dapat dibaca.", ex);
        }
    }

    public Task SetEnabledAsync(bool enabled, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsSupported)
        {
            throw new AutoStartException(UnsupportedReason ?? "Autostart tidak didukung di platform ini.");
        }

        if (enabled)
        {
            ValidateLaunchTarget();
        }

        try
        {
            SetWindowsEnabled(enabled);
        }
        catch (AutoStartException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gagal mengubah autostart.");
            throw new AutoStartException(
                enabled ? "Autostart gagal diaktifkan di sistem operasi." : "Autostart gagal dinonaktifkan di sistem operasi.",
                ex);
        }

        return Task.CompletedTask;
    }

    private void ValidateLaunchTarget()
    {
        if (string.IsNullOrWhiteSpace(_launchFilePath) || !File.Exists(_launchFilePath))
        {
            throw new AutoStartException("Path executable DBackup tidak ditemukan; autostart tidak dapat diaktifkan.");
        }

        if (!string.IsNullOrWhiteSpace(_launchArgument) && !File.Exists(_launchArgument))
        {
            throw new AutoStartException("File aplikasi DBackup tidak ditemukan; autostart tidak dapat diaktifkan.");
        }
    }

    private void SetWindowsEnabled(bool enabled)
    {
        var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
        if (key is null)
        {
            throw new AutoStartException("Registry autostart tidak dapat diakses.");
        }

        using (key)
        {
            if (enabled)
            {
                key.SetValue(RunValueName, BuildWindowsCommand(), RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
    }

    private string BuildWindowsCommand()
    {
        return _launchArgument is null
            ? QuoteWindowsArgument(_launchFilePath!)
            : $"{QuoteWindowsArgument(_launchFilePath!)} {QuoteWindowsArgument(_launchArgument)}";
    }

    private static string QuoteWindowsArgument(string value) => $"\"{value.Replace("\"", "\\\"")}\"";
}
