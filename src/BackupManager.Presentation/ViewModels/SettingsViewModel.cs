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
    private readonly IAutoStartService _autoStart;
    private readonly AppVersionInfo _appVersion;
    private readonly ILogger<SettingsViewModel> _logger;
    private AppSettings? _lastLoadedSettings;
    private bool _lastAutoStartEnabled;

    [ObservableProperty]
    private string _globalParallelismText = "2";

    [ObservableProperty]
    private string _connectTimeoutText = "15";

    [ObservableProperty]
    private string _shutdownTimeoutText = "60";

    [ObservableProperty]
    private string _partialCleanupHoursText = "24";

    [ObservableProperty]
    private bool _trayModeEnabled;

    [ObservableProperty]
    private bool _autoStartEnabled;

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
    private string _cloudApiBaseUrl = string.Empty;

    [ObservableProperty]
    private string _cloudInstanceName = string.Empty;

    [ObservableProperty]
    private string _cloudApiKeyInput = string.Empty;

    [ObservableProperty]
    private bool _isReplacingCloudApiKey;

    [ObservableProperty]
    private bool _isDeleteCloudApiKeyConfirmVisible;

    [ObservableProperty]
    private bool _hasStoredCloudApiKey;

    [ObservableProperty]
    private string _cloudApiKeyStatusText = "Belum ada API key tersimpan.";

    [ObservableProperty]
    private IBrush _cloudApiKeyStatusBrush = UiFormat.NeutralBrush;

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
        IAutoStartService autoStart,
        AppVersionInfo appVersion,
        ILogger<SettingsViewModel> logger)
    {
        _settings = settings;
        _secrets = secrets;
        _dumpTools = dumpTools;
        _scheduler = scheduler;
        _coordinator = coordinator;
        _navigation = navigation;
        _dialogs = dialogs;
        _autoStart = autoStart;
        _appVersion = appVersion;
        _logger = logger;
        AppVersionText = appVersion.Display;
        BundledToolPath = dumpTools.GetBundledToolsDirectory();
    }

    public string AppVersionText { get; }

    public bool ShowCloudApiKeyField => !HasStoredCloudApiKey || IsReplacingCloudApiKey;
    public bool CanReplaceCloudApiKey => HasStoredCloudApiKey && !IsReplacingCloudApiKey;
    public bool CanDeleteCloudApiKey => HasStoredCloudApiKey && !IsReplacingCloudApiKey;
    public bool ShowCancelReplaceCloudApiKey => HasStoredCloudApiKey && IsReplacingCloudApiKey;
    public string CloudApiKeyFieldLabel => HasStoredCloudApiKey
        ? "API key baru"
        : "API key global (berlaku untuk semua profil)";

    public bool ShowTraySection => _autoStart.IsSupported;
    public bool ShowAutoStartOption => _autoStart.IsSupported && TrayModeEnabled;
    public bool IsAutoStartSupported => _autoStart.IsSupported;
    public string AutoStartHint => _autoStart.IsSupported
        ? "Saat login, DBackup dijalankan otomatis ke system tray tanpa menampilkan jendela."
        : _autoStart.UnsupportedReason ?? "Autostart tidak didukung di platform ini.";

    partial void OnTrayModeEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowAutoStartOption));
        if (value)
        {
            AutoStartEnabled = _lastAutoStartEnabled;
        }
        else
        {
            AutoStartEnabled = false;
        }
    }

    partial void OnHasStoredCloudApiKeyChanged(bool value) => NotifyCloudApiKeyUiChanged();
    partial void OnIsReplacingCloudApiKeyChanged(bool value) => NotifyCloudApiKeyUiChanged();

    private void NotifyCloudApiKeyUiChanged()
    {
        OnPropertyChanged(nameof(ShowCloudApiKeyField));
        OnPropertyChanged(nameof(CanReplaceCloudApiKey));
        OnPropertyChanged(nameof(CanDeleteCloudApiKey));
        OnPropertyChanged(nameof(ShowCancelReplaceCloudApiKey));
        OnPropertyChanged(nameof(CloudApiKeyFieldLabel));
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
            CloudApiBaseUrl = settings.CloudApiBaseUrl ?? string.Empty;
            CloudInstanceName = settings.CloudInstanceName ?? string.Empty;
            CloudApiKeyInput = string.Empty;
            IsReplacingCloudApiKey = false;
            IsDeleteCloudApiKeyConfirmVisible = false;
            TrayModeEnabled = _autoStart.IsSupported && settings.TrayModeEnabled;
            _lastLoadedSettings = settings.Clone();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gagal memuat pengaturan.");
            ShowError("Pengaturan gagal dimuat dari database lokal.");
        }

        await RefreshCloudKeyStatusAsync();
        await RefreshAutoStartStatusAsync();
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

        var newApiKey = CloudApiKeyInput.Trim();
        if (IsReplacingCloudApiKey && newApiKey.Length == 0)
        {
            ShowError("API key baru wajib diisi, atau tekan Batal untuk mempertahankan API key yang tersimpan.");
            return;
        }

        IsBusy = true;
        try
        {
            var normalizedInstance = string.IsNullOrWhiteSpace(CloudInstanceName)
                ? null
                : CloudUploadSettings.NormalizeCloudInstanceName(CloudInstanceName);
            var instanceNameInvalid = !string.IsNullOrWhiteSpace(CloudInstanceName) && string.IsNullOrEmpty(normalizedInstance);
            var settings = new AppSettings
            {
                GlobalParallelism = parallelism,
                ConnectTimeoutSeconds = connectTimeout,
                ShutdownTimeoutSeconds = shutdownTimeout,
                PartialCleanupHours = cleanupHours,
                DumpToolPath = string.IsNullOrWhiteSpace(DumpToolPath) ? null : DumpToolPath.Trim(),
                CloudApiBaseUrl = string.IsNullOrWhiteSpace(CloudApiBaseUrl) ? null : CloudApiBaseUrl.Trim(),
                CloudInstanceName = normalizedInstance,
                TrayModeEnabled = _autoStart.IsSupported && TrayModeEnabled
            };

            var validationErrors = SettingsService.Validate(settings);
            if (instanceNameInvalid)
            {
                validationErrors.Add("Nama instance hanya boleh berisi huruf, angka, dan garis bawah (maksimal 64 karakter).");
            }

            if (validationErrors.Count > 0)
            {
                throw new ProfileValidationException(validationErrors.Distinct().ToList());
            }

            var previousAutoStart = _lastAutoStartEnabled;
            var desiredAutoStart = settings.TrayModeEnabled && AutoStartEnabled;
            var autoStartChanged = desiredAutoStart != previousAutoStart;
            await _settings.SaveAsync(settings, CancellationToken.None);
            try
            {
                if (autoStartChanged)
                {
                    await _autoStart.SetEnabledAsync(desiredAutoStart, CancellationToken.None);
                }
            }
            catch (AutoStartException ex)
            {
                await RollbackSettingsAsync();
                RestoreTrayModeUiFromLastSettings();
                if (autoStartChanged)
                {
                    await TryRestoreAutoStartAsync(previousAutoStart);
                }

                ShowError($"Pengaturan tidak disimpan karena autostart gagal diatur: {ex.SafeMessage}");
                await RefreshCloudKeyStatusAsync();
                await RefreshAutoStartStatusAsync();
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Gagal mengatur autostart.");
                await RollbackSettingsAsync();
                RestoreTrayModeUiFromLastSettings();
                if (autoStartChanged)
                {
                    await TryRestoreAutoStartAsync(previousAutoStart);
                }

                ShowError("Pengaturan tidak disimpan karena autostart gagal diatur.");
                await RefreshCloudKeyStatusAsync();
                await RefreshAutoStartStatusAsync();
                return;
            }

            try
            {
                if (newApiKey.Length > 0)
                {
                    await _secrets.StoreAsync(CloudUploadSettings.ApiKeySecretRef, newApiKey, CancellationToken.None);
                }
            }
            catch (SecretStoreException ex)
            {
                await RollbackSettingsAsync();
                RestoreTrayModeUiFromLastSettings();
                if (autoStartChanged)
                {
                    await TryRestoreAutoStartAsync(previousAutoStart);
                }

                ShowError($"Pengaturan tidak disimpan karena API key gagal diproses: {ex.SafeMessage}");
                await RefreshCloudKeyStatusAsync();
                await RefreshAutoStartStatusAsync();
                return;
            }

            _lastLoadedSettings = settings.Clone();
            _lastAutoStartEnabled = desiredAutoStart;
            CloudApiKeyInput = string.Empty;
            IsReplacingCloudApiKey = false;
            IsDeleteCloudApiKeyConfirmVisible = false;
            HasSuccess = true;
            SuccessMessage = "Pengaturan berhasil disimpan.";
            await RefreshCloudKeyStatusAsync();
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

    private async Task RollbackSettingsAsync()
    {
        if (_lastLoadedSettings is null)
        {
            return;
        }

        try
        {
            await _settings.SaveAsync(_lastLoadedSettings.Clone(), CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gagal mengembalikan pengaturan setelah perubahan API key gagal.");
        }
    }

    private async Task RefreshAutoStartStatusAsync()
    {
        var enabled = false;
        if (_autoStart.IsSupported)
        {
            try
            {
                enabled = await _autoStart.IsEnabledAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Gagal membaca status autostart.");
            }
        }

        _lastAutoStartEnabled = enabled;
        AutoStartEnabled = TrayModeEnabled && enabled;
    }

    private void RestoreTrayModeUiFromLastSettings()
    {
        if (_lastLoadedSettings is not null)
        {
            TrayModeEnabled = _lastLoadedSettings.TrayModeEnabled;
        }
    }

    private async Task TryRestoreAutoStartAsync(bool enabled)
    {
        if (!_autoStart.IsSupported)
        {
            return;
        }

        try
        {
            await _autoStart.SetEnabledAsync(enabled, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gagal mengembalikan status autostart.");
        }
    }

    private async Task RefreshCloudKeyStatusAsync()
    {
        try
        {
            var storedKey = await _secrets.RetrieveAsync(CloudUploadSettings.ApiKeySecretRef, CancellationToken.None);
            HasStoredCloudApiKey = !string.IsNullOrWhiteSpace(storedKey);
            CloudApiKeyStatusText = HasStoredCloudApiKey
                ? "API key upload tersimpan di OS secret store."
                : "Belum ada API key upload tersimpan.";
            CloudApiKeyStatusBrush = HasStoredCloudApiKey ? UiFormat.SuccessBrush : UiFormat.NeutralBrush;
        }
        catch (SecretStoreException ex)
        {
            HasStoredCloudApiKey = false;
            CloudApiKeyStatusText = $"Secret store tidak tersedia: {ex.SafeMessage}";
            CloudApiKeyStatusBrush = UiFormat.DangerBrush;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gagal memeriksa status API key upload.");
            HasStoredCloudApiKey = false;
            CloudApiKeyStatusText = "Status API key upload tidak dapat diperiksa.";
            CloudApiKeyStatusBrush = UiFormat.DangerBrush;
        }
    }

    [RelayCommand]
    private void StartReplaceCloudApiKey()
    {
        if (!HasStoredCloudApiKey || IsReplacingCloudApiKey || IsBusy)
        {
            return;
        }

        IsDeleteCloudApiKeyConfirmVisible = false;
        CloudApiKeyInput = string.Empty;
        IsReplacingCloudApiKey = true;
    }

    [RelayCommand]
    private void CancelReplaceCloudApiKey()
    {
        IsReplacingCloudApiKey = false;
        CloudApiKeyInput = string.Empty;
    }

    [RelayCommand]
    private void RequestDeleteCloudApiKey()
    {
        if (!HasStoredCloudApiKey || IsReplacingCloudApiKey || IsBusy)
        {
            return;
        }

        IsDeleteCloudApiKeyConfirmVisible = true;
    }

    [RelayCommand]
    private void CancelDeleteCloudApiKey() => IsDeleteCloudApiKeyConfirmVisible = false;

    [RelayCommand]
    private async Task ConfirmDeleteCloudApiKeyAsync()
    {
        if (!HasStoredCloudApiKey || IsReplacingCloudApiKey || !IsDeleteCloudApiKeyConfirmVisible || IsBusy)
        {
            return;
        }

        ClearBanners();
        IsBusy = true;
        try
        {
            await _secrets.DeleteAsync(CloudUploadSettings.ApiKeySecretRef, CancellationToken.None);
            IsDeleteCloudApiKeyConfirmVisible = false;
            IsReplacingCloudApiKey = false;
            CloudApiKeyInput = string.Empty;
            await RefreshCloudKeyStatusAsync();
            HasSuccess = true;
            SuccessMessage = "API key upload berhasil dihapus.";
        }
        catch (SecretStoreException ex)
        {
            IsDeleteCloudApiKeyConfirmVisible = false;
            ShowError($"API key gagal dihapus: {ex.SafeMessage}");
        }
        catch (Exception ex)
        {
            IsDeleteCloudApiKeyConfirmVisible = false;
            _logger.LogError(ex, "Gagal menghapus API key upload.");
            ShowError("API key gagal dihapus karena kesalahan tak terduga.");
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
