using System.Collections.ObjectModel;
using Avalonia.Media;
using BackupManager.Application;
using BackupManager.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace BackupManager.Presentation.ViewModels;

public partial class ProfileRowViewModel : ObservableObject
{
    private readonly Func<ProfileRowViewModel, Task> _backup;
    private readonly Func<ProfileRowViewModel, Task> _cancel;
    private readonly Func<ProfileRowViewModel, Task> _edit;
    private readonly Func<ProfileRowViewModel, Task> _history;
    private readonly Func<ProfileRowViewModel, Task> _delete;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _serverDatabase = string.Empty;

    [ObservableProperty]
    private string _tableCountText = "0 tabel";

    [ObservableProperty]
    private string _scheduleText = "Manual";

    [ObservableProperty]
    private string _nextRunText = "–";

    [ObservableProperty]
    private string _lastBackupText = "Belum ada";

    [ObservableProperty]
    private string _statusText = "Belum ada";

    [ObservableProperty]
    private IBrush _statusBackground = UiFormat.NeutralBrush;

    [ObservableProperty]
    private string _enabledText = "Nonaktif";

    [ObservableProperty]
    private string _progressText = string.Empty;

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    private bool _isCancelVisible;

    [ObservableProperty]
    private bool _canBackup;

    [ObservableProperty]
    private string? _activeMessage;

    [ObservableProperty]
    private bool _hasActiveMessage;

    [ObservableProperty]
    private string _enabledBadgeText = "Nonaktif";

    [ObservableProperty]
    private string _compressionText = "Off";

    [ObservableProperty]
    private string _autoUploadText = "Off";

    [ObservableProperty]
    private bool _isDeleteConfirmVisible;

    public ProfileRowViewModel(
        BackupProfile profile,
        BackupRun? latestRun,
        DateTimeOffset? nextRun,
        ActiveBackupInfo? active,
        Func<ProfileRowViewModel, Task> backup,
        Func<ProfileRowViewModel, Task> cancel,
        Func<ProfileRowViewModel, Task> edit,
        Func<ProfileRowViewModel, Task> history,
        Func<ProfileRowViewModel, Task> delete)
    {
        ProfileId = profile.Id;
        Name = profile.Name;
        ServerDatabase = $"{profile.Host}:{profile.Port} / {profile.DatabaseName}";
        TableCountText = $"{profile.SelectedTables.Count} tabel";
        ScheduleText = UiFormat.DescribeSchedule(profile);
        NextRunText = UiFormat.DescribeNextRun(nextRun, profile);
        EnabledText = profile.IsEnabled ? "Aktif" : "Nonaktif";
        EnabledBadgeText = EnabledText;
        CompressionText = profile.CompressOutput ? "On (gzip)" : "Off";
        AutoUploadText = profile.AutoUploadEnabled ? "On" : "Off";
        IsEnabled = profile.IsEnabled;
        _backup = backup;
        _cancel = cancel;
        _edit = edit;
        _history = history;
        _delete = delete;

        BackupNowCommand = new AsyncRelayCommand(() => _backup(this), () => CanBackup);
        CancelCommand = new AsyncRelayCommand(() => _cancel(this), () => IsCancelVisible);
        EditCommand = new AsyncRelayCommand(() => _edit(this));
        HistoryCommand = new AsyncRelayCommand(() => _history(this));
        RequestDeleteCommand = new RelayCommand(() => IsDeleteConfirmVisible = true);
        CancelDeleteCommand = new RelayCommand(() => IsDeleteConfirmVisible = false);
        ConfirmDeleteCommand = new AsyncRelayCommand(async () =>
        {
            IsDeleteConfirmVisible = false;
            await _delete(this);
        });

        if (latestRun is not null)
        {
            LastBackupText = UiFormat.FormatLocal(latestRun.StartedAtUtc ?? latestRun.CreatedAtUtc);
            StatusText = UiFormat.StatusText(latestRun.Status);
            StatusBackground = UiFormat.StatusBrush(latestRun.Status);
        }

        ActiveRecordId = active?.RunId;
        if (active is not null)
        {
            IsActive = true;
            IsCancelVisible = true;
            CanBackup = false;
            ApplyActive(active.RunId, active.Phase, active.BytesWritten, TimeSpan.Zero);
        }
        else
        {
            CanBackup = profile.IsEnabled;
            IsCancelVisible = false;
        }
    }

    public Guid ProfileId { get; }
    public bool IsEnabled { get; }
    public Guid? ActiveRecordId { get; private set; }

    public AsyncRelayCommand BackupNowCommand { get; }
    public AsyncRelayCommand CancelCommand { get; }
    public AsyncRelayCommand EditCommand { get; }
    public AsyncRelayCommand HistoryCommand { get; }
    public RelayCommand RequestDeleteCommand { get; }
    public RelayCommand CancelDeleteCommand { get; }
    public AsyncRelayCommand ConfirmDeleteCommand { get; }

    public void ApplyActive(Guid runId, BackupPhase phase, long bytes, TimeSpan elapsed)
    {
        ActiveRecordId = runId;
        IsActive = true;
        IsCancelVisible = true;
        CanBackup = false;
        StatusText = UiFormat.PhaseText(phase);
        StatusBackground = phase switch
        {
            BackupPhase.Failed => UiFormat.DangerBrush,
            BackupPhase.Cancelled => UiFormat.NeutralBrush,
            BackupPhase.Completed => UiFormat.SuccessBrush,
            BackupPhase.Queued or BackupPhase.WaitingForSlot => UiFormat.WarningBrush,
            _ => UiFormat.InfoBrush
        };
        ProgressText = $"{UiFormat.PhaseText(phase)} • {UiFormat.FormatBytes(bytes)} • {UiFormat.FormatElapsed(elapsed)}";
        RaiseCommandStates();
    }

    public void ApplyTerminal(BackupProgress progress)
    {
        ActiveRecordId = null;
        IsActive = false;
        IsCancelVisible = false;
        CanBackup = IsEnabled;
        StatusText = progress.Phase switch
        {
            BackupPhase.Completed => "Sukses",
            BackupPhase.Cancelled => "Dibatalkan",
            _ => "Gagal"
        };
        StatusBackground = progress.Phase switch
        {
            BackupPhase.Completed => UiFormat.SuccessBrush,
            BackupPhase.Cancelled => UiFormat.NeutralBrush,
            _ => UiFormat.DangerBrush
        };
        ProgressText = progress.Phase == BackupPhase.Completed
            ? $"Selesai • {UiFormat.FormatBytes(progress.BytesWritten)} • {UiFormat.FormatElapsed(progress.Elapsed)}"
            : progress.Message ?? string.Empty;
        ActiveMessage = progress.Message;
        HasActiveMessage = !string.IsNullOrWhiteSpace(progress.Message);
        RaiseCommandStates();
    }

    public void SetActiveMessage(string? message)
    {
        ActiveMessage = message;
        HasActiveMessage = !string.IsNullOrWhiteSpace(message);
    }

    public void ClearActiveMessage()
    {
        ActiveMessage = null;
        HasActiveMessage = false;
    }

    private void RaiseCommandStates()
    {
        BackupNowCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }
}

public partial class DashboardViewModel : ObservableObject
{
    private readonly ProfileService _profiles;
    private readonly IHistoryService _history;
    private readonly IBackupCoordinator _coordinator;
    private readonly IBackupScheduler _scheduler;
    private readonly INavigationService _navigation;
    private readonly IUiDispatcher _dispatcher;
    private readonly ILogger<DashboardViewModel> _logger;
    private readonly Dictionary<Guid, ProfileRowViewModel> _rowsByProfile = new();
    private bool _reloadScheduled;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isRefreshing;

    [ObservableProperty]
    private bool _hasProfiles;

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    public DashboardViewModel(
        ProfileService profiles,
        IHistoryService history,
        IBackupCoordinator coordinator,
        IBackupScheduler scheduler,
        INavigationService navigation,
        IUiDispatcher dispatcher,
        ILogger<DashboardViewModel> logger)
    {
        _profiles = profiles;
        _history = history;
        _coordinator = coordinator;
        _scheduler = scheduler;
        _navigation = navigation;
        _dispatcher = dispatcher;
        _logger = logger;
        _coordinator.ProgressChanged += OnProgressChanged;
    }

    public ObservableCollection<ProfileRowViewModel> Profiles { get; } = new();

    public async Task InitializeAsync()
    {
        await LoadAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        IsRefreshing = true;
        try
        {
            await LoadAsync();
        }
        finally
        {
            IsRefreshing = false;
        }
    }

    [RelayCommand]
    private Task AddProfileAsync() => _navigation.OpenProfileFormAsync(null);

    public async Task LoadAsync()
    {
        IsLoading = true;
        try
        {
            var profiles = await _profiles.GetAllAsync(CancellationToken.None);
            var ids = profiles.Select(p => p.Id).ToList();
            var latestRuns = await _history.GetLatestForProfilesAsync(ids, CancellationToken.None);
            var active = _coordinator.GetActive().ToDictionary(a => a.ProfileId);

            Profiles.Clear();
            _rowsByProfile.Clear();

            foreach (var profile in profiles)
            {
                DateTimeOffset? nextRun = null;
                if (profile.IsEnabled && profile.ScheduleEnabled)
                {
                    try
                    {
                        nextRun = await _scheduler.GetNextRunAsync(profile.Id, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Gagal membaca jadwal berikutnya untuk profil {ProfileId}", profile.Id);
                    }
                }

                latestRuns.TryGetValue(profile.Id, out var latestRun);
                active.TryGetValue(profile.Id, out var activeInfo);
                var row = new ProfileRowViewModel(
                    profile,
                    latestRun,
                    nextRun,
                    activeInfo,
                    BackupNowAsync,
                    CancelAsync,
                    EditAsync,
                    HistoryAsync,
                    DeleteAsync);
                Profiles.Add(row);
                _rowsByProfile[profile.Id] = row;
            }

            HasProfiles = Profiles.Count > 0;
            if (HasProfiles)
            {
                HasError = false;
                ErrorMessage = string.Empty;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gagal memuat daftar profil.");
            HasError = true;
            ErrorMessage = "Gagal memuat daftar profil dari database lokal.";
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private void DismissError()
    {
        HasError = false;
        ErrorMessage = string.Empty;
    }

    private async Task BackupNowAsync(ProfileRowViewModel row)
    {
        row.ClearActiveMessage();
        row.CanBackup = false;
        HasError = false;
        try
        {
            var run = await _coordinator.RunAsync(row.ProfileId, TriggerType.Manual);
            await LoadAsync();
            if (run.Status == RunStatus.Failed && !string.IsNullOrWhiteSpace(run.SafeErrorMessage))
            {
                HasError = true;
                ErrorMessage = run.SafeErrorMessage!;
            }
            else if (run.Status == RunStatus.Cancelled)
            {
                HasError = false;
            }
        }
        catch (BackupOperationException ex)
        {
            HasError = true;
            ErrorMessage = ex.SafeMessage;
            await LoadAsync();
        }
        catch (OperationCanceledException)
        {
            await LoadAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Backup manual gagal untuk profil {ProfileId}", row.ProfileId);
            HasError = true;
            ErrorMessage = "Backup gagal dijalankan karena kesalahan tak terduga. Periksa log aplikasi.";
            await LoadAsync();
        }
        finally
        {
            row.CanBackup = row.IsEnabled && row.ActiveRecordId is null;
        }
    }

    private async Task CancelAsync(ProfileRowViewModel row)
    {
        if (row.ActiveRecordId is { } runId)
        {
            await _coordinator.CancelAsync(runId);
        }
    }

    private Task EditAsync(ProfileRowViewModel row) => _navigation.OpenProfileFormAsync(row.ProfileId);

    private Task HistoryAsync(ProfileRowViewModel row) => _navigation.OpenHistoryAsync(row.ProfileId);

    private async Task DeleteAsync(ProfileRowViewModel row)
    {
        if (row.ActiveRecordId is not null)
        {
            HasError = true;
            ErrorMessage = "Profil tidak dapat dihapus saat backup sedang berjalan. Batalkan atau tunggu backup selesai.";
            return;
        }

        try
        {
            await _profiles.DeleteAsync(row.ProfileId, CancellationToken.None);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gagal menghapus profil {ProfileId}", row.ProfileId);
            HasError = true;
            ErrorMessage = "Profil gagal dihapus karena kesalahan tak terduga. Periksa log aplikasi.";
        }
    }

    private void OnProgressChanged(object? sender, BackupProgress e)
    {
        _dispatcher.Post(() =>
        {
            if (!_rowsByProfile.TryGetValue(e.ProfileId, out var row))
            {
                return;
            }

            switch (e.Phase)
            {
                case BackupPhase.Completed:
                case BackupPhase.Failed:
                case BackupPhase.Cancelled:
                    row.ApplyTerminal(e);
                    ScheduleReload();
                    break;
                default:
                    row.ApplyActive(e.RunId, e.Phase, e.BytesWritten, e.Elapsed);
                    break;
            }
        });
    }

    private void ScheduleReload()
    {
        if (_reloadScheduled)
        {
            return;
        }

        _reloadScheduled = true;
        _ = Task.Run(async () =>
        {
            await Task.Delay(150);
            _dispatcher.Post(async () =>
            {
                try
                {
                    await LoadAsync();
                }
                finally
                {
                    _reloadScheduled = false;
                }
            });
        });
    }
}
