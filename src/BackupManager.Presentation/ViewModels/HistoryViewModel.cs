using System.Collections.ObjectModel;
using System.Text.Json;
using Avalonia.Media;
using BackupManager.Application;
using BackupManager.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace BackupManager.Presentation.ViewModels;

public partial class RunRowViewModel : ObservableObject
{
    public RunRowViewModel(
        BackupRun run,
        Func<RunRowViewModel, Task> openFolder,
        Func<RunRowViewModel, Task> copyError)
    {
        var started = run.StartedAtUtc ?? run.CreatedAtUtc;
        StartedText = UiFormat.FormatLocal(started);
        TriggerText = UiFormat.TriggerText(run.TriggerType);
        StatusText = UiFormat.StatusText(run.Status);
        StatusBackground = UiFormat.StatusBrush(run.Status);
        DurationText = UiFormat.FormatDuration(run.DurationMs);
        SizeText = run.OutputBytes > 0 ? UiFormat.FormatBytes(run.OutputBytes) : "–";
        OutputPath = run.OutputPath ?? string.Empty;
        HasOutput = !string.IsNullOrWhiteSpace(run.OutputPath);
        OutputText = HasOutput ? OutputPath : "Tidak ada file";

        try
        {
            var tables = JsonSerializer.Deserialize<List<string>>(run.TablesSnapshotJson) ?? new List<string>();
            TableCountText = $"{tables.Count} tabel";
            TableNamesText = tables.Count > 0 ? string.Join(", ", tables) : "Tidak ada tabel";
        }
        catch (JsonException)
        {
            TableCountText = "–";
            TableNamesText = "Snapshot tabel tidak tersedia";
        }

        var hasError = !string.IsNullOrWhiteSpace(run.ErrorCode) || !string.IsNullOrWhiteSpace(run.SafeErrorMessage);
        HasError = hasError;
        if (hasError)
        {
            var codePart = string.IsNullOrWhiteSpace(run.ErrorCode) ? "ERROR" : run.ErrorCode;
            ErrorText = $"{codePart}: {(string.IsNullOrWhiteSpace(run.SafeErrorMessage) ? "Tanpa detail aman." : run.SafeErrorMessage)}";
        }
        else
        {
            ErrorText = string.Empty;
        }

        SafeErrorCopyText = hasError
            ? $"Waktu: {StartedText}\nTrigger: {TriggerText}\nStatus: {StatusText}\nKode: {run.ErrorCode}\nPesan: {run.SafeErrorMessage}"
            : string.Empty;

        OpenFolderCommand = new AsyncRelayCommand(() => openFolder(this), () => HasOutput);
        CopyErrorCommand = new AsyncRelayCommand(() => copyError(this), () => HasError);
    }

    public string StartedText { get; }
    public string TriggerText { get; }
    public string StatusText { get; }
    public IBrush StatusBackground { get; }
    public string DurationText { get; }
    public string SizeText { get; }
    public string TableCountText { get; }
    public string TableNamesText { get; }
    public string OutputPath { get; }
    public string OutputText { get; }
    public bool HasOutput { get; }
    public bool HasError { get; }
    public string ErrorText { get; }
    public string SafeErrorCopyText { get; }

    public AsyncRelayCommand OpenFolderCommand { get; }
    public AsyncRelayCommand CopyErrorCommand { get; }
}

public partial class HistoryViewModel : ObservableObject
{
    private const int PageSize = 100;

    private readonly ProfileService _profiles;
    private readonly IHistoryService _history;
    private readonly INavigationService _navigation;
    private readonly IPlatformDialogService _dialogs;
    private readonly ILogger<HistoryViewModel> _logger;

    private Guid _profileId;
    private int _totalCount;

    [ObservableProperty]
    private string _profileName = string.Empty;

    [ObservableProperty]
    private string _subtitle = string.Empty;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _hasMore;

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private bool _isEmpty;

    [ObservableProperty]
    private string _summaryText = string.Empty;

    public HistoryViewModel(
        ProfileService profiles,
        IHistoryService history,
        INavigationService navigation,
        IPlatformDialogService dialogs,
        ILogger<HistoryViewModel> logger)
    {
        _profiles = profiles;
        _history = history;
        _navigation = navigation;
        _dialogs = dialogs;
        _logger = logger;
    }

    public ObservableCollection<RunRowViewModel> Runs { get; } = new();

    public async Task InitializeAsync(Guid profileId)
    {
        _profileId = profileId;
        var profile = await _profiles.GetByIdAsync(profileId, CancellationToken.None);
        ProfileName = profile?.Name ?? "Profil tidak ditemukan";
        Subtitle = profile is null ? string.Empty : $"{profile.DisplayServer} • {profile.SelectedTables.Count} tabel terpilih";
        await ReloadAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync() => await ReloadAsync();

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (IsLoading || !HasMore)
        {
            return;
        }

        await LoadPageAsync(Runs.Count);
    }

    [RelayCommand]
    private Task BackAsync() => _navigation.ShowDashboardAsync();

    [RelayCommand]
    private void DismissError()
    {
        HasError = false;
        ErrorMessage = string.Empty;
    }

    private async Task ReloadAsync()
    {
        Runs.Clear();
        _totalCount = 0;
        HasMore = false;
        IsEmpty = false;
        HasError = false;
        ErrorMessage = string.Empty;
        try
        {
            _totalCount = await _history.CountAsync(_profileId, CancellationToken.None);
            await LoadPageAsync(0);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gagal memuat riwayat untuk profil {ProfileId}", _profileId);
            HasError = true;
            ErrorMessage = "Riwayat backup gagal dimuat dari database lokal.";
        }
    }

    private async Task LoadPageAsync(int offset)
    {
        IsLoading = true;
        try
        {
            var page = await _history.GetRunsAsync(_profileId, offset, PageSize, CancellationToken.None);
            foreach (var run in page)
            {
                Runs.Add(new RunRowViewModel(run, OpenFolderAsync, CopyErrorAsync));
            }

            HasMore = Runs.Count < _totalCount;
            IsEmpty = Runs.Count == 0;
            SummaryText = _totalCount == 0
                ? "Belum ada riwayat backup untuk profil ini."
                : $"Menampilkan {Runs.Count} dari {_totalCount} backup.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gagal memuat halaman riwayat untuk profil {ProfileId}", _profileId);
            HasError = true;
            ErrorMessage = "Sebagian riwayat backup gagal dimuat.";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task OpenFolderAsync(RunRowViewModel row)
    {
        if (!row.HasOutput)
        {
            return;
        }

        try
        {
            await _dialogs.OpenFolderAsync(row.OutputPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gagal membuka folder output.");
            HasError = true;
            ErrorMessage = "Folder output tidak dapat dibuka. Path: " + row.OutputPath;
        }
    }

    private async Task CopyErrorAsync(RunRowViewModel row)
    {
        if (!row.HasError)
        {
            return;
        }

        try
        {
            await _dialogs.CopyTextAsync(row.SafeErrorCopyText);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Gagal menyalin pesan error aman.");
            HasError = true;
            ErrorMessage = "Pesan error tidak dapat disalin ke clipboard.";
        }
    }
}
