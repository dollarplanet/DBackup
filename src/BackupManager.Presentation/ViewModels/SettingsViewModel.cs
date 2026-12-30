using System.Globalization;
using Avalonia.Media;
using BackupManager.Application;
using BackupManager.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace BackupManager.Presentation.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    private readonly IAppSettingsService _settings;
    private readonly ISecretStore _secrets;
    private readonly IDumpToolService _dumpTools;
    private readonly IBackupScheduler _scheduler;
    private readonly IBackupCoordinator _coordinator;
    private readonly INavigationService _navigation;
    private readonly IPlatformDialogService _dialogs;
    private readonly ILogger<SettingsViewModel> _logger;

    [ObservableProperty]
    private string _globalParallelismText = "2";

    [ObservableProperty]
    private string _connectTimeoutText = "15";

    [ObservableProperty]
    private string _shutdownTimeoutText = "60";

    [ObservableProperty]
    private string _partialCleanupHoursText = "24";

    [ObservableProperty]
    private string _dumpToolPath = string.Empty;

    [ObservableProperty]
    private string _toolStatusText = "Belum diperiksa.";

    [ObservableProperty]
    private IBrush _toolStatusBrush = UiFormat.NeutralBrush;

    [ObservableProperty]
    private string _secretStatusText = "Belum diperiksa.";

    [ObservableProperty]
    private IBrush _secretStatusBrush = UiFormat.NeutralBrush;

    [ObservableProperty]
    private string _schedulerStatusText = "Belum diperiksa.";

    [ObservableProperty]
    private IBrush _schedulerStatusBrush = UiFormat.NeutralBrush;

    [ObservableProperty]
    private string _activeInfoText = "0 backup aktif";

    [ObservableProperty]
    private string _bundledToolPath = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private bool _hasSuccess;

    [ObservableProperty]
    private string _successMessage = string.Empty;

    public SettingsViewModel(
        IAppSettingsService settings,
        ISecretStore secrets,
        IDumpToolService dumpTools,
        IBackupScheduler scheduler,
        IBackupCoordinator coordinator,
        INavigationService navigation,
        IPlatformDialogService dialogs,
        ILogger<SettingsViewModel> logger)
    {
        _settings = settings;
        _secrets = secrets;
        _dumpTools = dumpTools;
        _scheduler = scheduler;
        _coordinator = coordinator;
        _navigation = navigation;
        _dialogs = dialogs;
        _logger = logger;
        BundledToolPath = dumpTools.GetBundledToolsDirectory();
    }

    public async Task InitializeAsync()
    {
        ClearBanners();
        try
        {
            var settings = await _settings.GetAsync(CancellationToken.None);
            GlobalParallelismText = settings.GlobalParallelism.ToString(CultureInfo.InvariantCulture);
            ConnectTimeoutText = settings.ConnectTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
            ShutdownTimeoutText = settings.ShutdownTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
            PartialCleanupHoursText = settings.PartialCleanupHours.ToString(CultureInfo.InvariantCulture);
            DumpToolPath = settings.DumpToolPath ?? string.Empty;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gagal memuat pengaturan.");
            ShowError("Pengaturan gagal dimuat dari database lokal.");
        }

        await RefreshStatusAsync();
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsBusy)
        {
            return;
        }

        ClearBanners();
        if (!TryParse(GlobalParallelismText, out var parallelism) ||
            !TryParse(ConnectTimeoutText, out var connectTimeout) ||
            !TryParse(ShutdownTimeoutText, out var shutdownTimeout) ||
            !TryParse(PartialCleanupHoursText, out var cleanupHours))
        {
            ShowError("Semua isian angka pengaturan harus berupa bilangan bulat yang valid.");
            return;
        }

        IsBusy = true;
        try
        {
            var settings = new AppSettings
            {
                GlobalParallelism = parallelism,
                ConnectTimeoutSeconds = connectTimeout,
                ShutdownTimeoutSeconds = shutdownTimeout,
                PartialCleanupHours = cleanupHours,
                DumpToolPath = string.IsNullOrWhiteSpace(DumpToolPath) ? null : DumpToolPath.Trim()
            };
            await _settings.SaveAsync(settings, CancellationToken.None);
            HasSuccess = true;
            SuccessMessage = "Pengaturan berhasil disimpan.";
            await RefreshStatusAsync();
        }
        catch (ProfileValidationException ex)
        {
            ShowError("Periksa kembali pengaturan:\n• " + string.Join("\n• ", ex.Errors));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gagal menyimpan pengaturan.");
            ShowError("Pengaturan gagal disimpan karena kesalahan tak terduga.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task BrowseToolAsync()
    {
        var start = string.IsNullOrWhiteSpace(DumpToolPath) ? null : Path.GetDirectoryName(DumpToolPath);
        var selected = await _dialogs.PickFileAsync("Pilih executable mysqldump", start, executableOnly: true);
        if (!string.IsNullOrWhiteSpace(selected))
        {
            DumpToolPath = selected;
        }
    }

    [RelayCommand]
    private async Task TestToolAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ClearBanners();
        try
        {
            var info = string.IsNullOrWhiteSpace(DumpToolPath)
                ? await _dumpTools.ResolveAsync(CancellationToken.None)
                : await _dumpTools.ValidatePathAsync(DumpToolPath, CancellationToken.None);
            ApplyToolStatus(info);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gagal menguji executable mysqldump.");
            ToolStatusText = "Terjadi kesalahan saat menguji executable mysqldump.";
            ToolStatusBrush = UiFormat.DangerBrush;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RefreshStatusAsync()
    {
        try
        {
            var secretStatus = await _secrets.GetStatusAsync(CancellationToken.None);
            SecretStatusText = secretStatus.Available
                ? $"Tersedia — {secretStatus.ProviderName}. {secretStatus.Message}"
                : $"Tidak tersedia — {secretStatus.Message}";
            SecretStatusBrush = secretStatus.Available ? UiFormat.SuccessBrush : UiFormat.DangerBrush;

            var tool = await _dumpTools.ResolveAsync(CancellationToken.None);
            ApplyToolStatus(tool);

            SchedulerStatusText = _scheduler.IsStarted
                ? $"Scheduler aktif (Quartz in-process) • {_scheduler.ScheduledJobCount} jadwal terdaftar"
                : "Scheduler tidak berjalan";
            SchedulerStatusBrush = _scheduler.IsStarted ? UiFormat.SuccessBrush : UiFormat.WarningBrush;

            var active = _coordinator.GetActive();
            var waiting = active.Count(a => a.Phase is BackupPhase.Queued or BackupPhase.WaitingForSlot);
            var running = active.Count - waiting;
            ActiveInfoText = $"{running} berjalan • {waiting} menunggu • {_coordinator.ActiveCount} aktif";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gagal memperbarui status aplikasi.");
        }
    }

    [RelayCommand]
    private Task BackAsync() => _navigation.ShowDashboardAsync();

    [RelayCommand]
    private void DismissError() => ClearErrorOnly();

    [RelayCommand]
    private void DismissSuccess() => HasSuccess = false;

    private void ApplyToolStatus(DumpToolInfo info)
    {
        ToolStatusText = info.Available
            ? $"{info.Message}\nPath: {info.Path}"
            : info.Message;
        ToolStatusBrush = info.Available ? UiFormat.SuccessBrush : UiFormat.DangerBrush;
    }

    private static bool TryParse(string text, out int value)
        => int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    private void ShowError(string message)
    {
        HasError = true;
        ErrorMessage = message;
        HasSuccess = false;
    }

    private void ClearErrorOnly()
    {
        HasError = false;
        ErrorMessage = string.Empty;
    }

    private void ClearBanners()
    {
        HasError = false;
        ErrorMessage = string.Empty;
        HasSuccess = false;
        SuccessMessage = string.Empty;
    }
}
