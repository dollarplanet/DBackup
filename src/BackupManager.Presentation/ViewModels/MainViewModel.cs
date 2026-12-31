using BackupManager.Application;
using BackupManager.Presentation.ViewModels;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BackupManager.Presentation;

public partial class MainViewModel : ObservableObject, INavigationService
{
    private readonly IServiceProvider _services;
    private readonly IBackupCoordinator _coordinator;
    private readonly IBackupScheduler _scheduler;
    private readonly IUiDispatcher _dispatcher;
    private readonly AppVersionInfo _appVersion;
    private readonly ILogger<MainViewModel> _logger;

    [ObservableProperty]
    private object? _currentPage;

    [ObservableProperty]
    private string _pageTitle = "Dashboard";

    [ObservableProperty]
    private string _schedulerStatusText = "Scheduler belum berjalan";

    [ObservableProperty]
    private string _activeSummaryText = "0 backup aktif";

    [ObservableProperty]
    private bool _isCloseDialogOpen;

    [ObservableProperty]
    private string _closeDialogMessage = string.Empty;

    public MainViewModel(
        IServiceProvider services,
        IBackupCoordinator coordinator,
        IBackupScheduler scheduler,
        IUiDispatcher dispatcher,
        AppVersionInfo appVersion,
        ILogger<MainViewModel> logger)
    {
        _services = services;
        _coordinator = coordinator;
        _scheduler = scheduler;
        _dispatcher = dispatcher;
        _appVersion = appVersion;
        _logger = logger;
        _coordinator.ProgressChanged += OnProgressChanged;
        RefreshStatus();
    }

    public event Action? CloseWindowRequested;

    public bool HasActiveBackups => _coordinator.HasActiveRuns;

    public string AppVersionText => _appVersion.Display;

    public async Task ShowDashboardAsync()
    {
        var dashboard = ActivatorUtilities.CreateInstance<DashboardViewModel>(_services);
        PageTitle = "Dashboard";
        CurrentPage = dashboard;
        await dashboard.InitializeAsync();
        RefreshStatus();
    }

    public async Task OpenProfileFormAsync(Guid? profileId)
    {
        var form = ActivatorUtilities.CreateInstance<ProfileFormViewModel>(_services);
        PageTitle = profileId is null ? "Tambah Profil" : "Ubah Profil";
        CurrentPage = form;
        await form.InitializeAsync(profileId);
    }

    public async Task OpenHistoryAsync(Guid profileId)
    {
        var history = ActivatorUtilities.CreateInstance<HistoryViewModel>(_services);
        PageTitle = "Riwayat Backup";
        CurrentPage = history;
        await history.InitializeAsync(profileId);
    }

    public async Task ShowSettingsAsync()
    {
        var settings = ActivatorUtilities.CreateInstance<SettingsViewModel>(_services);
        PageTitle = "Pengaturan & Status";
        CurrentPage = settings;
        await settings.InitializeAsync();
    }

    [RelayCommand]
    private Task ShowDashboard() => ShowDashboardAsync();

    [RelayCommand]
    private Task ShowSettings() => ShowSettingsAsync();

    public void HandleCloseRequest()
    {
        RefreshStatus();
        if (_coordinator.ActiveCount == 0)
        {
            CloseWindowRequested?.Invoke();
            return;
        }

        CloseDialogMessage =
            $"Masih ada {_coordinator.ActiveCount} backup yang berjalan atau menunggu. Pilih untuk menunggu hingga selesai atau batalkan backup secara eksplisit sebelum keluar.";
        IsCloseDialogOpen = true;
    }

    [RelayCommand]
    private void Stay()
    {
        IsCloseDialogOpen = false;
    }

    [RelayCommand]
    private async Task WaitAndCloseAsync()
    {
        IsCloseDialogOpen = false;
        while (_coordinator.ActiveCount > 0)
        {
            await Task.Delay(250);
        }

        CloseWindowRequested?.Invoke();
    }

    [RelayCommand]
    private async Task CancelAndCloseAsync()
    {
        IsCloseDialogOpen = false;
        _coordinator.CancelAll();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (_coordinator.ActiveCount > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(150);
        }

        CloseWindowRequested?.Invoke();
    }

    private void OnProgressChanged(object? sender, BackupProgress e)
    {
        _dispatcher.Post(RefreshStatus);
        if (e.Phase is BackupPhase.Completed or BackupPhase.Failed or BackupPhase.Cancelled)
        {
            // Coordinator membersihkan daftar aktif di blok finally setelah event terminal dipublikasikan.
            _ = Task.Run(async () =>
            {
                await Task.Delay(250);
                _dispatcher.Post(RefreshStatus);
            });
        }
    }

    private void RefreshStatus()
    {
        SchedulerStatusText = _scheduler.IsStarted
            ? $"Aktif • {_scheduler.ScheduledJobCount} jadwal"
            : "Tidak berjalan";

        var active = _coordinator.GetActive();
        var waiting = active.Count(a => a.Phase is BackupPhase.Queued or BackupPhase.WaitingForSlot);
        var running = active.Count - waiting;
        ActiveSummaryText = $"{running} berjalan • {waiting} menunggu • {_coordinator.ActiveCount} aktif";
    }
}
