using BackupManager.Application;
using BackupManager.Domain;
using BackupManager.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace BackupManager.UnitTests;

internal sealed class FakeTimeProvider : TimeProvider
{
    public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 29, 10, 30, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => UtcNow;
}

internal sealed class FakeSecretStore : ISecretStore
{
    public Dictionary<string, string> Secrets { get; } = new();
    public bool Available { get; set; } = true;

    public Task<SecretStoreStatus> GetStatusAsync(CancellationToken ct)
        => Task.FromResult(new SecretStoreStatus(Available, "Fake", Available ? "Tersedia" : "Tidak tersedia"));

    public Task StoreAsync(string secretRef, string secret, CancellationToken ct)
    {
        if (!Available) throw new SecretStoreException(ErrorCodes.SecretStoreUnavailable, "Secret store tidak tersedia.");
        Secrets[secretRef] = secret;
        return Task.CompletedTask;
    }

    public Task<string?> RetrieveAsync(string secretRef, CancellationToken ct)
    {
        if (!Available) throw new SecretStoreException(ErrorCodes.SecretStoreUnavailable, "Secret store tidak tersedia.");
        return Task.FromResult(Secrets.TryGetValue(secretRef, out var value) ? value : null);
    }

    public Task DeleteAsync(string secretRef, CancellationToken ct)
    {
        if (!Available) throw new SecretStoreException(ErrorCodes.SecretStoreUnavailable, "Secret store tidak tersedia.");
        Secrets.Remove(secretRef);
        return Task.CompletedTask;
    }
}

internal sealed class FakeMetadataService : IMySqlMetadataService
{
    public List<string> Tables { get; set; } = ["users", "orders", "invoices"];
    public string? FailureMessage { get; set; }
    public int TestConnectionCalls;
    public List<ConnectionRequest> Requests { get; } = new();

    public Task<ConnectionTestResult> TestConnectionAsync(ConnectionRequest request, CancellationToken ct)
    {
        Interlocked.Increment(ref TestConnectionCalls);
        lock (Requests) { Requests.Add(request); }
        if (FailureMessage is not null)
        {
            return Task.FromResult(new ConnectionTestResult(false, FailureMessage));
        }

        return Task.FromResult(new ConnectionTestResult(true, "Koneksi berhasil ke MySQL 8.4.0.", "8.4.0", "MySQL"));
    }

    public Task<IReadOnlyList<string>> LoadBaseTablesAsync(ConnectionRequest request, CancellationToken ct)
    {
        if (FailureMessage is not null)
        {
            throw new ConnectionOperationException(ErrorCodes.DatabaseUnreachable, FailureMessage);
        }

        IReadOnlyList<string> copy = Tables.ToList();
        return Task.FromResult(copy);
    }

    public Task<IReadOnlyList<string>> FindMissingTablesAsync(ConnectionRequest request, IReadOnlyCollection<string> tables, CancellationToken ct)
    {
        if (FailureMessage is not null)
        {
            throw new ConnectionOperationException(ErrorCodes.DatabaseUnreachable, FailureMessage);
        }

        var existing = new HashSet<string>(Tables, StringComparer.Ordinal);
        IReadOnlyList<string> missing = tables.Where(t => !existing.Contains(t)).ToList();
        return Task.FromResult(missing);
    }
}

internal sealed class FakeDumpToolService : IDumpToolService
{
    public DumpToolInfo Info { get; set; } = new(true, "/fake/mysqldump", "8.4.13", "MySQL", null, "MySQL mysqldump 8.4.13 siap digunakan.");

    public Task<DumpToolInfo> ResolveAsync(CancellationToken ct) => Task.FromResult(Info);

    public Task<DumpToolInfo> ValidatePathAsync(string path, CancellationToken ct) => Task.FromResult(Info);

    public string GetBundledToolsDirectory() => "/fake/tools";
}

internal sealed class FakeDumpRunner : IDumpRunner
{
    private int _current;
    private int _maxConcurrent;

    public Func<DumpExecutionRequest, CancellationToken, Task<DumpProcessResult>> Handler { get; set; } = DefaultHandler;
    public List<DumpExecutionRequest> Requests { get; } = new();
    public int MaxConcurrent => _maxConcurrent;

    public async Task<DumpProcessResult> RunAsync(DumpExecutionRequest request, CancellationToken ct)
    {
        var current = Interlocked.Increment(ref _current);
        InterlockedMax(ref _maxConcurrent, current);
        lock (Requests)
        {
            Requests.Add(request);
        }

        try
        {
            return await Handler(request, ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _current);
        }
    }

    private static Task<DumpProcessResult> DefaultHandler(DumpExecutionRequest request, CancellationToken ct)
    {
        File.WriteAllText(request.PartialOutputPath, "-- dump data\n");
        return Task.FromResult(new DumpProcessResult(0, false, false, 10));
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int initial;
        do
        {
            initial = target;
            if (value <= initial)
            {
                return;
            }
        } while (Interlocked.CompareExchange(ref target, value, initial) != initial);
    }
}

internal sealed class FakeSettingsService : IAppSettingsService
{
    public AppSettings Value { get; set; } = new();

    public event EventHandler? Changed;

    public Task<AppSettings> GetAsync(CancellationToken ct) => Task.FromResult(Value.Clone());

    public Task SaveAsync(AppSettings settings, CancellationToken ct)
    {
        Value = settings.Clone();
        Changed?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }
}

internal sealed class FakeAutoStartService : IAutoStartService
{
    public bool IsSupported { get; set; } = true;
    public string? UnsupportedReason { get; set; }
    public bool Enabled { get; set; }
    public Exception? Failure { get; set; }
    public List<bool> Calls { get; } = [];

    public Task<bool> IsEnabledAsync(CancellationToken ct) => Task.FromResult(Enabled);

    public Task SetEnabledAsync(bool enabled, CancellationToken ct)
    {
        Calls.Add(enabled);
        if (Failure is not null)
        {
            throw Failure;
        }

        Enabled = enabled;
        return Task.CompletedTask;
    }
}

internal sealed class TestContext : IAsyncDisposable
{
    private TestContext(string root)
    {
        Root = root;
        OutputDir = Path.Combine(root, "output");
        Directory.CreateDirectory(OutputDir);
        Time = new FakeTimeProvider();
        Factory = new SqliteConnectionFactory(Path.Combine(root, "dbackup.db"));
        ProfileRepository = new SqliteProfileRepository(Factory);
        RunRepository = new SqliteRunRepository(Factory);
        SettingsRepository = new SqliteSettingsRepository(Factory);
        UploadRepository = new SqliteUploadJobRepository(Factory, Time);
        Secrets = new FakeSecretStore();
        Metadata = new FakeMetadataService();
        Tools = new FakeDumpToolService();
        Runner = new FakeDumpRunner();
        Settings = new FakeSettingsService();
    }

    public string Root { get; }
    public string OutputDir { get; }
    public SqliteConnectionFactory Factory { get; }
    public SqliteProfileRepository ProfileRepository { get; }
    public SqliteRunRepository RunRepository { get; }
    public SqliteSettingsRepository SettingsRepository { get; }
    public SqliteUploadJobRepository UploadRepository { get; }
    public FakeTimeProvider Time { get; }
    public FakeSecretStore Secrets { get; }
    public FakeMetadataService Metadata { get; }
    public FakeDumpToolService Tools { get; }
    public FakeDumpRunner Runner { get; }
    public FakeSettingsService Settings { get; }

    public static async Task<TestContext> CreateAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "dbackup-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var context = new TestContext(root);
        await SqliteDatabaseInitializer.InitializeAsync(context.Factory);
        return context;
    }

    public BackupProfile NewProfile(string name = "Billing", string? secret = "s3cret!", bool enabled = true, params string[] tables)
    {
        var id = Guid.NewGuid();
        return new BackupProfile
        {
            Id = id,
            Name = name,
            Host = "127.0.0.1",
            Port = 3306,
            DatabaseName = "billing",
            Username = "backup",
            SecretRef = $"dbackup-profile-{id:N}",
            TlsMode = TlsMode.Required,
            SelectedTables = tables.Length > 0 ? tables.ToList() : ["users", "orders"],
            OutputDirectory = OutputDir,
            FileNamePattern = "{profile}_{timestamp}_{id}.sql",
            ScheduleEnabled = false,
            ScheduleKind = ScheduleKind.Daily,
            ScheduleTime = new TimeOnly(2, 0),
            TimeZoneId = "UTC",
            IsEnabled = enabled,
            CreatedAtUtc = Time.UtcNow.UtcDateTime,
            UpdatedAtUtc = Time.UtcNow.UtcDateTime
        };
    }

    public async Task<BackupProfile> AddProfileAsync(BackupProfile profile, string? password = "s3cret!")
    {
        if (password is not null)
        {
            Secrets.Secrets[profile.SecretRef] = password;
        }

        await ProfileRepository.AddAsync(profile, CancellationToken.None);
        return profile;
    }

    public BackupCoordinator CreateCoordinator(IBackupUploadQueue? uploadQueue = null)
        => new(
            ProfileRepository,
            RunRepository,
            Secrets,
            Metadata,
            Tools,
            Runner,
            Settings,
            NullLogger<BackupCoordinator>.Instance,
            Time,
            uploadQueue);

    public async ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        await Task.Yield();
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
