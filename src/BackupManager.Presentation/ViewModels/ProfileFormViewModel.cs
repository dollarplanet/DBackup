using System.Collections.ObjectModel;
using System.Globalization;
using BackupManager.Application;
using BackupManager.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Pattern = BackupManager.Domain.FileNamePattern;

namespace BackupManager.Presentation.ViewModels;

public partial class TableItemViewModel : ObservableObject
{
    public TableItemViewModel(string name, bool isSelected, bool isUnavailable)
    {
        Name = name;
        _isSelected = isSelected;
        _isUnavailable = isUnavailable;
    }

    public string Name { get; }

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isUnavailable;

    partial void OnIsSelectedChanged(bool value) => SelectionChanged?.Invoke();
    partial void OnIsUnavailableChanged(bool value) => SelectionChanged?.Invoke();

    public Action? SelectionChanged { get; set; }
}

public partial class ProfileFormViewModel : ObservableObject
{
    private readonly ProfileService _profileService;
    private readonly ConnectionService _connectionService;
    private readonly IBackupScheduler _scheduler;
    private readonly INavigationService _navigation;
    private readonly IPlatformDialogService _dialogs;
    private readonly ILogger<ProfileFormViewModel> _logger;

    private Guid? _profileId;
    private string? _existingSecretRef;
    private BackupProfile? _existingProfile;
    private bool _existingHasPassword;
    private bool _suppressPreview;

    [ObservableProperty]
    private string _title = "Tambah Profil";

    [ObservableProperty]
    private string _subtitle = "Lengkapi data koneksi, pilih tabel, lalu atur output dan jadwal.";

    [ObservableProperty]
    private string _passwordHint = "Opsional. Kosongkan jika database tidak memakai password.";

    [ObservableProperty]
    private bool _removeStoredPassword;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _host = string.Empty;

    [ObservableProperty]
    private string _portText = "3306";

    [ObservableProperty]
    private string _databaseName = string.Empty;

    [ObservableProperty]
    private string _username = string.Empty;

    [ObservableProperty]
    private string _password = string.Empty;

    [ObservableProperty]
    private string _tlsCaPath = string.Empty;

    [ObservableProperty]
    private string _outputDirectory = string.Empty;

    [ObservableProperty]
    private string _fileNamePattern = Pattern.DefaultPattern;

    [ObservableProperty]
    private string _fileNamePreview = string.Empty;

    [ObservableProperty]
    private bool _compressOutput;

    [ObservableProperty]
    private bool _autoUploadEnabled;

    [ObservableProperty]
    private ChoiceOption? _selectedTlsOption;

    [ObservableProperty]
    private ChoiceOption? _selectedScheduleKindOption;

    [ObservableProperty]
    private string _scheduleTimeText = "02:00";

    [ObservableProperty]
    private ChoiceOption? _selectedTimeZoneOption;

    [ObservableProperty]
    private bool _scheduleEnabled;

    [ObservableProperty]
    private string _schedulePreview = string.Empty;

    [ObservableProperty]
    private bool _monday = true;

    [ObservableProperty]
    private bool _tuesday;

    [ObservableProperty]
    private bool _wednesday;

    [ObservableProperty]
    private bool _thursday;

    [ObservableProperty]
    private bool _friday;

    [ObservableProperty]
    private bool _saturday;

    [ObservableProperty]
    private bool _sunday;

    [ObservableProperty]
    private bool _isEnabled;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private bool _hasConnectionMessage;

    [ObservableProperty]
    private bool _connectionIsSuccess;

    [ObservableProperty]
    private bool _connectionIsError;

    [ObservableProperty]
    private string _connectionMessage = string.Empty;

    [ObservableProperty]
    private string _selectedTablesText = "0 tabel dipilih";

    [ObservableProperty]
    private string _tablesEmptyText = "Belum ada daftar tabel. Isi data koneksi lalu klik \"Muat Daftar Tabel\".";

    public ProfileFormViewModel(
        ProfileService profileService,
        ConnectionService connectionService,
        IBackupScheduler scheduler,
        INavigationService navigation,
        IPlatformDialogService dialogs,
        ILogger<ProfileFormViewModel> logger)
    {
        _profileService = profileService;
        _connectionService = connectionService;
        _scheduler = scheduler;
        _navigation = navigation;
        _dialogs = dialogs;
        _logger = logger;

        TlsOptions =
        [
            new ChoiceOption(nameof(TlsMode.Required), "Wajib (Required) — default, verifikasi TLS"),
            new ChoiceOption(nameof(TlsMode.Preferred), "Diutamakan (Preferred)"),
            new ChoiceOption(nameof(TlsMode.Disabled), "Nonaktif (Disabled) — tidak disarankan")
        ];
        ScheduleKindOptions =
        [
            new ChoiceOption(nameof(ScheduleKind.Daily), "Harian"),
            new ChoiceOption(nameof(ScheduleKind.Weekly), "Mingguan")
        ];
        var zones = TimeZoneInfo.GetSystemTimeZones()
            .Select(z => new ChoiceOption(z.Id, $"{z.Id} — {z.DisplayName}"))
            .OrderBy(z => z.Value, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var localId = TimeZoneInfo.Local.Id;
        if (zones.All(z => z.Value != localId))
        {
            zones.Insert(0, new ChoiceOption(localId, localId));
        }

        TimeZoneOptions = zones;
        _suppressPreview = true;
        _selectedTlsOption = TlsOptions[0];
        _selectedScheduleKindOption = ScheduleKindOptions[0];
        _selectedTimeZoneOption = TimeZoneOptions.FirstOrDefault(z => z.Value == localId) ?? TimeZoneOptions[0];
        _outputDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "DBackup");
        _suppressPreview = false;
        UpdateFileNamePreview();
        UpdateSchedulePreview();
    }

    public IReadOnlyList<ChoiceOption> TlsOptions { get; }
    public IReadOnlyList<ChoiceOption> ScheduleKindOptions { get; }
    public IReadOnlyList<ChoiceOption> TimeZoneOptions { get; private set; }

    public ObservableCollection<TableItemViewModel> Tables { get; } = new();

    public bool IsWeekly => SelectedScheduleKindOption?.Value == nameof(ScheduleKind.Weekly);
    public bool HasNoTables => Tables.Count == 0;
    public bool IsRemovePasswordVisible => _profileId is not null && _existingHasPassword;
    public bool IsPasswordInputEnabled => !RemoveStoredPassword;

    public async Task InitializeAsync(Guid? profileId)
    {
        _profileId = profileId;
        ClearMessages();
        if (profileId is null)
        {
            Title = "Tambah Profil";
            Subtitle = "Lengkapi data koneksi, pilih tabel, lalu atur output dan jadwal.";
            _existingHasPassword = false;
            RemoveStoredPassword = false;
            CompressOutput = false;
            AutoUploadEnabled = false;
            PasswordHint = "Opsional. Kosongkan jika database tidak memakai password.";
            OnPropertyChanged(nameof(IsRemovePasswordVisible));
            OnPropertyChanged(nameof(IsPasswordInputEnabled));
            return;
        }

        Title = "Ubah Profil";
        Subtitle = "Perubahan jadwal langsung diterapkan setelah disimpan.";
        var profile = await _profileService.GetByIdAsync(profileId.Value, CancellationToken.None);
        if (profile is null)
        {
            HasError = true;
            ErrorMessage = "Profil yang akan diubah tidak ditemukan.";
            return;
        }

        _existingProfile = profile;
        _existingSecretRef = profile.SecretRef;
        _existingHasPassword = profile.HasPassword;
        RemoveStoredPassword = false;
        PasswordHint = profile.HasPassword
            ? "Kosongkan untuk mempertahankan password tersimpan, atau centang opsi hapus password di bawah."
            : "Profil ini tidak memakai password. Isi hanya jika ingin menambahkan password.";
        OnPropertyChanged(nameof(IsRemovePasswordVisible));
        OnPropertyChanged(nameof(IsPasswordInputEnabled));
        _suppressPreview = true;
        Name = profile.Name;
        Host = profile.Host;
        PortText = profile.Port.ToString(CultureInfo.InvariantCulture);
        DatabaseName = profile.DatabaseName;
        Username = profile.Username;
        SelectedTlsOption = TlsOptions.FirstOrDefault(o => o.Value == profile.TlsMode.ToString()) ?? TlsOptions[0];
        TlsCaPath = profile.TlsCaPath ?? string.Empty;
        OutputDirectory = profile.OutputDirectory;
        FileNamePattern = profile.FileNamePattern;
        CompressOutput = profile.CompressOutput;
        AutoUploadEnabled = profile.AutoUploadEnabled;
        ScheduleEnabled = profile.ScheduleEnabled;
        SelectedScheduleKindOption = ScheduleKindOptions.FirstOrDefault(o => o.Value == profile.ScheduleKind.ToString()) ?? ScheduleKindOptions[0];
        ScheduleTimeText = (profile.ScheduleTime ?? new TimeOnly(2, 0)).ToString("HH:mm", CultureInfo.InvariantCulture);
        var tzOption = TimeZoneOptions.FirstOrDefault(o => o.Value == profile.TimeZoneId);
        if (tzOption is null)
        {
            tzOption = new ChoiceOption(profile.TimeZoneId, profile.TimeZoneId);
            TimeZoneOptions = TimeZoneOptions.Append(tzOption).ToList();
        }

        SelectedTimeZoneOption = tzOption;
        Monday = profile.ScheduleDays.Contains(DayOfWeek.Monday);
        Tuesday = profile.ScheduleDays.Contains(DayOfWeek.Tuesday);
        Wednesday = profile.ScheduleDays.Contains(DayOfWeek.Wednesday);
        Thursday = profile.ScheduleDays.Contains(DayOfWeek.Thursday);
        Friday = profile.ScheduleDays.Contains(DayOfWeek.Friday);
        Saturday = profile.ScheduleDays.Contains(DayOfWeek.Saturday);
        Sunday = profile.ScheduleDays.Contains(DayOfWeek.Sunday);
        IsEnabled = profile.IsEnabled;
        _suppressPreview = false;

        Tables.Clear();
        foreach (var table in profile.SelectedTables)
        {
            Tables.Add(new TableItemViewModel(table, isSelected: true, isUnavailable: false) { SelectionChanged = UpdateTableSummary });
        }

        UpdateFileNamePreview();
        UpdateSchedulePreview();
        UpdateTableSummary();
        OnPropertyChanged(nameof(HasNoTables));

        await LoadTablesCoreAsync(showError: false);
    }

    partial void OnNameChanged(string value) => UpdateFileNamePreview();
    partial void OnDatabaseNameChanged(string value) => UpdateFileNamePreview();
    partial void OnFileNamePatternChanged(string value) => UpdateFileNamePreview();
    partial void OnCompressOutputChanged(bool value) => UpdateFileNamePreview();
    partial void OnSelectedScheduleKindOptionChanged(ChoiceOption? value)
    {
        OnPropertyChanged(nameof(IsWeekly));
        UpdateSchedulePreview();
    }

    partial void OnScheduleTimeTextChanged(string value) => UpdateSchedulePreview();
    partial void OnRemoveStoredPasswordChanged(bool value)
    {
        if (value)
        {
            Password = string.Empty;
        }

        OnPropertyChanged(nameof(IsPasswordInputEnabled));
    }

    partial void OnScheduleEnabledChanged(bool value) => UpdateSchedulePreview();
    partial void OnSelectedTimeZoneOptionChanged(ChoiceOption? value) => UpdateSchedulePreview();
    partial void OnMondayChanged(bool value) => UpdateSchedulePreview();
    partial void OnTuesdayChanged(bool value) => UpdateSchedulePreview();
    partial void OnWednesdayChanged(bool value) => UpdateSchedulePreview();
    partial void OnThursdayChanged(bool value) => UpdateSchedulePreview();
    partial void OnFridayChanged(bool value) => UpdateSchedulePreview();
    partial void OnSaturdayChanged(bool value) => UpdateSchedulePreview();
    partial void OnSundayChanged(bool value) => UpdateSchedulePreview();

    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ClearError();
        try
        {
            var draft = BuildDraft();
            var result = await _connectionService.TestConnectionAsync(draft, CancellationToken.None);
            if (!result.Success)
            {
                ShowConnection(false, result.Message);
                return;
            }

            var tableResult = await _connectionService.LoadTablesAsync(draft, CancellationToken.None);
            if (tableResult.Success)
            {
                MergeTables(tableResult.Tables);
                ShowConnection(true, $"{result.Message} {tableResult.Message} Pilih tabel yang akan di-backup.");
            }
            else
            {
                ShowConnection(false, $"{result.Message} Namun daftar tabel gagal dimuat: {tableResult.Message}");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Tes koneksi gagal karena kesalahan tak terduga.");
            ShowConnection(false, "Tes koneksi gagal karena kesalahan tak terduga.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task LoadTablesAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ClearError();
        try
        {
            await LoadTablesCoreAsync(showError: true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void SelectAllTables()
    {
        foreach (var table in Tables.Where(t => !t.IsUnavailable && !t.IsSelected))
        {
            table.IsSelected = true;
        }

        UpdateTableSummary();
    }

    [RelayCommand]
    private void ClearTables()
    {
        foreach (var table in Tables.Where(t => t.IsSelected))
        {
            table.IsSelected = false;
        }

        UpdateTableSummary();
    }

    [RelayCommand]
    private void RemoveUnavailableTables()
    {
        var unavailable = Tables.Where(t => t.IsUnavailable).ToList();
        foreach (var table in unavailable)
        {
            table.SelectionChanged = null;
            Tables.Remove(table);
        }

        UpdateTableSummary();
        OnPropertyChanged(nameof(HasNoTables));
    }

    [RelayCommand]
    private async Task BrowseOutputAsync()
    {
        var selected = await _dialogs.PickFolderAsync(string.IsNullOrWhiteSpace(OutputDirectory) ? null : OutputDirectory);
        if (!string.IsNullOrWhiteSpace(selected))
        {
            OutputDirectory = selected;
        }
    }

    [RelayCommand]
    private async Task BrowseCaAsync()
    {
        var start = string.IsNullOrWhiteSpace(TlsCaPath) ? null : Path.GetDirectoryName(TlsCaPath);
        var selected = await _dialogs.PickFileAsync("Pilih CA Certificate", start, executableOnly: false);
        if (!string.IsNullOrWhiteSpace(selected))
        {
            TlsCaPath = selected;
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsBusy)
        {
            return;
        }

        ClearError();
        if (!TryValidateLocal(out var localError))
        {
            ShowError(localError);
            return;
        }

        IsBusy = true;
        try
        {
            var draft = BuildDraft();
            await _profileService.SaveAsync(draft, CancellationToken.None);
            await _navigation.ShowDashboardAsync();
        }
        catch (ProfileValidationException ex)
        {
            ShowError("Periksa kembali data berikut:\n• " + string.Join("\n• ", ex.Errors));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Gagal menyimpan profil.");
            ShowError("Profil gagal disimpan karena kesalahan tak terduga. Periksa log aplikasi.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private Task CancelAsync() => _navigation.ShowDashboardAsync();

    [RelayCommand]
    private void DismissError() => ClearError();

    private async Task LoadTablesCoreAsync(bool showError)
    {
        var draft = BuildDraft();
        var result = await _connectionService.LoadTablesAsync(draft, CancellationToken.None);
        if (result.Success)
        {
            MergeTables(result.Tables);
            ShowConnection(true, result.Message);
        }
        else if (showError)
        {
            ShowConnection(false, result.Message);
        }
        else if (_existingProfile is not null && Tables.Count > 0)
        {
            ShowConnection(false, $"Daftar tabel tidak dapat dimuat ulang: {result.Message} Pilihan tabel lama tetap ditampilkan.");
        }
    }

    private void MergeTables(IReadOnlyList<string> serverTables)
    {
        var previous = Tables.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var serverSet = new HashSet<string>(serverTables, StringComparer.Ordinal);
        var merged = new List<TableItemViewModel>();

        foreach (var name in serverTables.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            var selected = previous.TryGetValue(name, out var old) && old.IsSelected;
            merged.Add(new TableItemViewModel(name, selected, isUnavailable: false) { SelectionChanged = UpdateTableSummary });
        }

        foreach (var old in previous.Values.Where(t => !serverSet.Contains(t.Name)).OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
        {
            merged.Add(new TableItemViewModel(old.Name, old.IsSelected, isUnavailable: true) { SelectionChanged = UpdateTableSummary });
        }

        Tables.Clear();
        foreach (var item in merged)
        {
            Tables.Add(item);
        }

        UpdateTableSummary();
        OnPropertyChanged(nameof(HasNoTables));
    }

    private void UpdateTableSummary()
    {
        var selected = Tables.Count(t => t.IsSelected);
        var available = Tables.Count(t => !t.IsUnavailable);
        var unavailableSelected = Tables.Count(t => t.IsSelected && t.IsUnavailable);
        var text = $"{selected} tabel dipilih";
        if (unavailableSelected > 0)
        {
            text += $" • {unavailableSelected} tidak tersedia";
        }

        if (Tables.Count > 0 && available == 0 && unavailableSelected > 0)
        {
            text = $"0 tabel tersedia • {unavailableSelected} tidak tersedia";
        }

        SelectedTablesText = text;
    }

    private ProfileDraft BuildDraft()
    {
        var port = int.TryParse(PortText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPort) ? parsedPort : 0;
        TimeOnly? scheduleTime = null;
        if (TimeOnly.TryParseExact(ScheduleTimeText.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedTime))
        {
            scheduleTime = parsedTime;
        }

        var days = new List<DayOfWeek>();
        if (Monday) days.Add(DayOfWeek.Monday);
        if (Tuesday) days.Add(DayOfWeek.Tuesday);
        if (Wednesday) days.Add(DayOfWeek.Wednesday);
        if (Thursday) days.Add(DayOfWeek.Thursday);
        if (Friday) days.Add(DayOfWeek.Friday);
        if (Saturday) days.Add(DayOfWeek.Saturday);
        if (Sunday) days.Add(DayOfWeek.Sunday);

        return new ProfileDraft
        {
            Id = _profileId,
            ExistingSecretRef = _existingSecretRef,
            Name = Name.Trim(),
            Host = Host.Trim(),
            Port = port,
            DatabaseName = DatabaseName.Trim(),
            Username = Username.Trim(),
            NewPassword = string.IsNullOrEmpty(Password) ? null : Password,
            RemoveStoredPassword = RemoveStoredPassword,
            ExistingHasPassword = _existingHasPassword,
            TlsMode = Enum.TryParse<TlsMode>(SelectedTlsOption?.Value, out var tls) ? tls : TlsMode.Required,
            TlsCaPath = string.IsNullOrWhiteSpace(TlsCaPath) ? null : TlsCaPath.Trim(),
            SelectedTables = Tables.Where(t => t.IsSelected && !t.IsUnavailable).Select(t => t.Name).ToList(),
            OutputDirectory = OutputDirectory.Trim(),
            FileNamePattern = FileNamePattern.Trim(),
            CompressOutput = CompressOutput,
            AutoUploadEnabled = AutoUploadEnabled,
            ScheduleEnabled = ScheduleEnabled,
            ScheduleKind = Enum.TryParse<ScheduleKind>(SelectedScheduleKindOption?.Value, out var kind) ? kind : ScheduleKind.Daily,
            ScheduleTime = scheduleTime,
            ScheduleDays = days,
            TimeZoneId = SelectedTimeZoneOption?.Value ?? TimeZoneInfo.Local.Id,
            IsEnabled = IsEnabled
        };
    }

    private bool TryValidateLocal(out string error)
    {
        error = string.Empty;
        if (!int.TryParse(PortText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            error = "Port harus berupa angka antara 1 dan 65535.";
            return false;
        }

        if (ScheduleEnabled && !TimeOnly.TryParseExact(ScheduleTimeText.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            error = "Format waktu jadwal harus HH:mm (contoh 02:00).";
            return false;
        }

        var unavailableSelected = Tables.Where(t => t.IsSelected && t.IsUnavailable).Select(t => t.Name).ToList();
        if (unavailableSelected.Count > 0)
        {
            error = $"Tabel berikut tidak tersedia di database: {string.Join(", ", unavailableSelected)}. Hapus pilihannya sebelum menyimpan.";
            return false;
        }

        return true;
    }

    private void UpdateFileNamePreview()
    {
        if (_suppressPreview)
        {
            return;
        }

        var pattern = string.IsNullOrWhiteSpace(FileNamePattern) ? Pattern.DefaultPattern : FileNamePattern.Trim();
        if (Pattern.Validate(pattern, out var error) is { Count: > 0 })
        {
            FileNamePreview = $"Pola belum valid: {error}";
            return;
        }

        var profileName = string.IsNullOrWhiteSpace(Name) ? "profil" : Name;
        var database = string.IsNullOrWhiteSpace(DatabaseName) ? "database" : DatabaseName;
        var sampleRun = Guid.Parse("a13f0000-0000-0000-0000-000000000000");
        var rendered = Pattern.Render(pattern, profileName, database, DateTime.UtcNow, sampleRun);
        FileNamePreview = Pattern.ApplyCompression(rendered, CompressOutput);
    }

    private void UpdateSchedulePreview()
    {
        if (_suppressPreview)
        {
            return;
        }

        if (!ScheduleEnabled)
        {
            SchedulePreview = "Jadwal nonaktif — backup hanya berjalan manual.";
            return;
        }

        if (!TimeOnly.TryParseExact(ScheduleTimeText.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            SchedulePreview = "Format waktu belum valid (gunakan HH:mm).";
            return;
        }

        var profile = new BackupProfile
        {
            ScheduleEnabled = true,
            ScheduleKind = Enum.TryParse<ScheduleKind>(SelectedScheduleKindOption?.Value, out var kind) ? kind : ScheduleKind.Daily,
            ScheduleTime = time,
            ScheduleDays = CollectDays(),
            TimeZoneId = SelectedTimeZoneOption?.Value ?? TimeZoneInfo.Local.Id
        };

        if (!ScheduleCron.TryBuild(profile, out _, out var error))
        {
            SchedulePreview = error ?? "Jadwal belum valid.";
            return;
        }

        var next = ScheduleCron.GetNextOccurrence(profile, DateTimeOffset.UtcNow);
        if (next is null)
        {
            SchedulePreview = "Jadwal valid. Waktu eksekusi berikutnya belum dapat dihitung.";
            return;
        }

        var local = TimeZoneInfo.ConvertTime(next.Value, ScheduleCron.ResolveTimeZone(profile.TimeZoneId));
        SchedulePreview = $"Jadwal berikutnya (perkiraan): {local:dd MMM yyyy HH:mm} ({profile.TimeZoneId})";
    }

    private List<DayOfWeek> CollectDays()
    {
        var days = new List<DayOfWeek>();
        if (Monday) days.Add(DayOfWeek.Monday);
        if (Tuesday) days.Add(DayOfWeek.Tuesday);
        if (Wednesday) days.Add(DayOfWeek.Wednesday);
        if (Thursday) days.Add(DayOfWeek.Thursday);
        if (Friday) days.Add(DayOfWeek.Friday);
        if (Saturday) days.Add(DayOfWeek.Saturday);
        if (Sunday) days.Add(DayOfWeek.Sunday);
        return days;
    }

    private void ShowConnection(bool success, string message)
    {
        HasConnectionMessage = true;
        ConnectionIsSuccess = success;
        ConnectionIsError = !success;
        ConnectionMessage = message;
    }

    private void ShowError(string message)
    {
        HasError = true;
        ErrorMessage = message;
    }

    private void ClearError()
    {
        HasError = false;
        ErrorMessage = string.Empty;
    }

    private void ClearMessages()
    {
        ClearError();
        HasConnectionMessage = false;
        ConnectionIsSuccess = false;
        ConnectionIsError = false;
        ConnectionMessage = string.Empty;
    }
}
