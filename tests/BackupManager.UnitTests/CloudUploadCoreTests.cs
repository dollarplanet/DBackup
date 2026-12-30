using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BackupManager.Application;
using BackupManager.Contracts;
using BackupManager.Infrastructure;
using BackupManager.WebApi;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BackupManager.UnitTests;

public class UploadProtocolTests
{
    [Theory]
    [InlineData("viovera", "VIOVERA")]
    [InlineData("  Acme_01 ", "ACME_01")]
    public void NormalizeInstanceName_UppercasesAndTrims(string input, string expected)
    {
        Assert.True(UploadProtocol.TryNormalizeInstanceName(input, out var normalized));
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("bad-name")]
    [InlineData("nama instance")]
    [InlineData("VIOVERA/../X")]
    public void NormalizeInstanceName_RejectsInvalidValues(string? input)
    {
        Assert.False(UploadProtocol.TryNormalizeInstanceName(input, out _));
    }

    [Theory]
    [InlineData("billing_20261230.sql", true)]
    [InlineData("laporan ünicode.sql.gz", true)]
    [InlineData("../evil.sql", false)]
    [InlineData("sub/evil.sql", false)]
    [InlineData("CON.sql", false)]
    [InlineData("name:stream.sql", false)]
    [InlineData(".", false)]
    public void ValidateFileName_AppliesSafetyRules(string fileName, bool expected)
    {
        Assert.Equal(expected, UploadProtocol.TryValidateFileName(fileName, out _));
    }

    [Fact]
    public void TryBuildEndpoint_PreservesBasePath()
    {
        Assert.True(CloudUploadSettings.TryBuildEndpoint("https://backup.example.test/dbackup", out var endpoint, out _));
        Assert.Equal("https://backup.example.test/dbackup/api/v1/backups", endpoint.ToString());
    }

    [Fact]
    public void TryBuildEndpoint_RejectsNonLoopbackHttpAndCredentials()
    {
        Assert.False(CloudUploadSettings.TryBuildEndpoint("http://backup.example.test", out _, out _));
        Assert.True(CloudUploadSettings.TryBuildEndpoint("http://127.0.0.1:5080", out _, out _));
        Assert.False(CloudUploadSettings.TryBuildEndpoint("https://user:pass@backup.example.test", out _, out _));
    }
}

public class CloudUploadSettingsTests
{
    [Fact]
    public async Task SettingsService_RoundTripsCloudSettingsAndNormalizesInstance()
    {
        await using var ctx = await TestContext.CreateAsync();
        var service = new SettingsService(ctx.SettingsRepository);
        var settings = new AppSettings
        {
            CloudApiBaseUrl = "https://backup.example.test/dbackup",
            CloudInstanceName = "viovera"
        };

        await service.SaveAsync(settings, CancellationToken.None);
        var loaded = await service.GetAsync(CancellationToken.None);

        Assert.Equal("https://backup.example.test/dbackup", loaded.CloudApiBaseUrl);
        Assert.Equal("VIOVERA", loaded.CloudInstanceName);
    }

    [Fact]
    public void SettingsValidation_RequiresCloudSettingsToBeAPairAndValid()
    {
        Assert.Empty(SettingsService.Validate(new AppSettings()));

        var urlOnly = SettingsService.Validate(new AppSettings
        {
            CloudApiBaseUrl = "https://backup.example.test"
        });
        Assert.Contains(urlOnly, e => e.Contains("bersama-sama"));

        var instanceOnly = SettingsService.Validate(new AppSettings
        {
            CloudInstanceName = "VIOVERA"
        });
        Assert.Contains(instanceOnly, e => e.Contains("bersama-sama"));

        var insecure = SettingsService.Validate(new AppSettings
        {
            CloudApiBaseUrl = "http://backup.example.test",
            CloudInstanceName = "VIOVERA"
        });
        Assert.Contains(insecure, e => e.Contains("HTTPS"));

        var invalidInstance = SettingsService.Validate(new AppSettings
        {
            CloudApiBaseUrl = "https://backup.example.test",
            CloudInstanceName = "nama-salah"
        });
        Assert.Contains(invalidInstance, e => e.Contains("Nama instance"));
    }
}

public class ProfileAutoUploadValidationTests
{
    private static ProfileDraft NewDraft(string name, string outputDir, bool autoUpload)
        => new()
        {
            Name = name,
            Host = "db.local",
            Port = 3306,
            DatabaseName = "billing",
            Username = "backup",
            OutputDirectory = outputDir,
            FileNamePattern = "{profile}_{timestamp}_{id}.sql",
            SelectedTables = ["users"],
            IsEnabled = true,
            ScheduleEnabled = false,
            TimeZoneId = "UTC",
            AutoUploadEnabled = autoUpload
        };

    private static ProfileService CreateService(TestContext ctx)
        => new(
            ctx.ProfileRepository,
            ctx.Secrets,
            new FakeScheduler(),
            NullLogger<ProfileService>.Instance,
            ctx.Time,
            ctx.Settings);

    [Fact]
    public async Task SaveAsync_EnableAutoUpload_RequiresGlobalUrlInstanceAndApiKey()
    {
        await using var ctx = await TestContext.CreateAsync();
        var service = CreateService(ctx);

        var missingConfig = await Assert.ThrowsAsync<ProfileValidationException>(
            () => service.SaveAsync(NewDraft("Upload Tanpa Konfigurasi", ctx.OutputDir, autoUpload: true), CancellationToken.None));
        Assert.Contains(missingConfig.Errors, e => e.Contains("URL dasar Web API"));
        Assert.Contains(missingConfig.Errors, e => e.Contains("Nama instance DBackup"));

        ctx.Settings.Value.CloudApiBaseUrl = "https://backup.example.test";
        ctx.Settings.Value.CloudInstanceName = "VIOVERA";
        var missingKey = await Assert.ThrowsAsync<ProfileValidationException>(
            () => service.SaveAsync(NewDraft("Upload Tanpa Key", ctx.OutputDir, autoUpload: true), CancellationToken.None));
        Assert.Contains(missingKey.Errors, e => e.Contains("API key upload"));
    }

    [Fact]
    public async Task SaveAsync_EnableAutoUpload_WithCompleteGlobalConfig_PersistsPerProfileFlag()
    {
        await using var ctx = await TestContext.CreateAsync();
        ctx.Settings.Value.CloudApiBaseUrl = "https://backup.example.test";
        ctx.Settings.Value.CloudInstanceName = "VIOVERA";
        ctx.Secrets.Secrets[CloudUploadSettings.ApiKeySecretRef] = "api-key";
        var service = CreateService(ctx);

        var saved = await service.SaveAsync(NewDraft("Upload Aktif", ctx.OutputDir, autoUpload: true), CancellationToken.None);
        var other = await service.SaveAsync(NewDraft("Upload Nonaktif", ctx.OutputDir, autoUpload: false), CancellationToken.None);

        var loaded = await ctx.ProfileRepository.GetByIdAsync(saved.Id, CancellationToken.None);
        var loadedOther = await ctx.ProfileRepository.GetByIdAsync(other.Id, CancellationToken.None);
        Assert.True(loaded!.AutoUploadEnabled);
        Assert.False(loadedOther!.AutoUploadEnabled);
    }
}

public class DotEnvAndRegistryTests
{
    [Fact]
    public void DotEnvParser_SupportsQuotesCommentsExportAndBlankValues()
    {
        var parsed = DotEnvFile.Parse("""
            # komentar
            VIOVERA_KEY = "abc#123" # komentar inline
            ACME_KEY='nilai dengan spasi'
            export STORAGE_ROOT=/var/lib/dbackup
            EMPTY=
            """);

        Assert.Equal("abc#123", parsed["VIOVERA_KEY"]);
        Assert.Equal("nilai dengan spasi", parsed["ACME_KEY"]);
        Assert.Equal("/var/lib/dbackup", parsed["STORAGE_ROOT"]);
        Assert.Equal(string.Empty, parsed["EMPTY"]);
    }

    [Fact]
    public void DotEnvParser_RejectsMalformedLines()
    {
        Assert.Throws<FormatException>(() => DotEnvFile.Parse("BUKAN_PASANGAN"));
        Assert.Throws<FormatException>(() => DotEnvFile.Parse("VIOVERA_KEY=\"tidak ditutup"));
    }

    [Fact]
    public void Registry_AcceptsMultipleInstancesAndRejectsWrongPairing()
    {
        var registry = InstanceKeyRegistry.FromDotEnv(new Dictionary<string, string>
        {
            ["VIOVERA_KEY"] = "kunci-viovera",
            ["ACME_KEY"] = "kunci-acme",
            ["STORAGE_ROOT"] = "/data"
        });

        Assert.Equal(2, registry.Count);
        Assert.True(registry.IsAuthorized("viovera", "kunci-viovera"));
        Assert.True(registry.IsAuthorized("ACME", "kunci-acme"));
        Assert.False(registry.IsAuthorized("VIOVERA", "kunci-acme"));
        Assert.False(registry.IsAuthorized("TIDAKADA", "kunci-viovera"));
        Assert.False(registry.IsAuthorized("VIOVERA", null));
    }

    [Fact]
    public void Registry_RejectsEmptyKeysAndDuplicateInstances()
    {
        Assert.Throws<InvalidOperationException>(() => InstanceKeyRegistry.FromDotEnv(new Dictionary<string, string>
        {
            ["VIOVERA_KEY"] = " "
        }));
        Assert.Throws<InvalidOperationException>(() => InstanceKeyRegistry.FromDotEnv(new Dictionary<string, string>
        {
            ["VIOVERA_KEY"] = "satu",
            ["viovera_KEY"] = "dua"
        }));
        Assert.Throws<InvalidOperationException>(() => InstanceKeyRegistry.FromDotEnv(new Dictionary<string, string>
        {
            ["_KEY"] = "tanpa-instance"
        }));
    }

    [Fact]
    public void Configuration_RequiresStorageRootAndParsesLimit()
    {
        Assert.Throws<InvalidOperationException>(() => WebApiConfiguration.FromVariables(
            new Dictionary<string, string>(),
            new Dictionary<string, string>(),
            "/tmp"));

        var config = WebApiConfiguration.FromVariables(
            new Dictionary<string, string>
            {
                ["VIOVERA_KEY"] = "rahasia",
                ["STORAGE_ROOT"] = "data",
                ["MAX_UPLOAD_MB"] = "5"
            },
            new Dictionary<string, string>(),
            "/tmp/dbackup-root");
        Assert.Equal("/tmp/dbackup-root/data", config.StorageRoot);
        Assert.Equal(5L * 1024 * 1024, config.MaxUploadBytes);
    }
}

public class WebApiUploadEndpointTests
{
    private const string Instance = "VIOVERA";
    private const string ApiKey = "kunci-viovera-rahasia";

    [Fact]
    public async Task Endpoint_RejectsMissingWrongAndMismatchedCredentials()
    {
        await using var host = await ApiTestHost.CreateAsync();
        var backupId = Guid.NewGuid();
        var bytes = Encoding.UTF8.GetBytes("backup-data");

        var missing = await host.SendAsync(null, null, backupId, bytes);
        var wrongKey = await host.SendAsync(Instance, "salah", backupId, bytes);
        var wrongInstance = await host.SendAsync("ACME", ApiKey, backupId, bytes);
        var unknownInstance = await host.SendAsync("TIDAKADA", ApiKey, backupId, bytes);

        Assert.Equal(StatusCodes.Status401Unauthorized, missing.StatusCode);
        Assert.Equal(StatusCodes.Status401Unauthorized, wrongKey.StatusCode);
        Assert.Equal(StatusCodes.Status401Unauthorized, wrongInstance.StatusCode);
        Assert.Equal(StatusCodes.Status401Unauthorized, unknownInstance.StatusCode);
        Assert.False(Directory.Exists(Path.Combine(host.StorageRoot, Instance)));
    }

    [Fact]
    public async Task Endpoint_StoresAtInstanceFolder_AndRetryIsIdempotent()
    {
        await using var host = await ApiTestHost.CreateAsync();
        var backupId = Guid.NewGuid();
        var bytes = Encoding.UTF8.GetBytes("-- dump data\nSELECT 1;");
        var fileName = "billing_20261230.sql";

        var first = await host.SendAsync(Instance, ApiKey, backupId, bytes, fileName);
        var second = await host.SendAsync(Instance, ApiKey, backupId, bytes, fileName);

        Assert.Equal(StatusCodes.Status201Created, first.StatusCode);
        Assert.Equal(StatusCodes.Status200OK, second.StatusCode);
        var firstJson = JsonDocument.Parse(first.Body).RootElement;
        var secondJson = JsonDocument.Parse(second.Body).RootElement;
        Assert.False(firstJson.GetProperty("alreadyExisted").GetBoolean());
        Assert.True(secondJson.GetProperty("alreadyExisted").GetBoolean());
        Assert.Equal(fileName, secondJson.GetProperty("fileName").GetString());

        var path = Path.Combine(host.StorageRoot, Instance, fileName);
        Assert.True(File.Exists(path));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.Single(Directory.GetFiles(Path.Combine(host.StorageRoot, Instance)));
        Assert.Empty(Directory.GetFiles(Path.Combine(host.StorageRoot, ".tmp")));
    }

    [Fact]
    public async Task Endpoint_UsesRunIdSuffixWhenFileNameIsAlreadyUsed()
    {
        await using var host = await ApiTestHost.CreateAsync();
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var fileName = "billing.sql";

        var first = await host.SendAsync(Instance, ApiKey, firstId, Encoding.UTF8.GetBytes("pertama"), fileName);
        var second = await host.SendAsync(Instance, ApiKey, secondId, Encoding.UTF8.GetBytes("kedua"), fileName);
        var retry = await host.SendAsync(Instance, ApiKey, secondId, Encoding.UTF8.GetBytes("kedua"), fileName);

        Assert.Equal(StatusCodes.Status201Created, first.StatusCode);
        Assert.Equal(StatusCodes.Status201Created, second.StatusCode);
        var expectedSecondName = $"billing-{secondId.ToString("N")[..8]}.sql";
        Assert.Equal(expectedSecondName, JsonDocument.Parse(second.Body).RootElement.GetProperty("fileName").GetString());
        Assert.Equal(StatusCodes.Status200OK, retry.StatusCode);
        Assert.Equal(expectedSecondName, JsonDocument.Parse(retry.Body).RootElement.GetProperty("fileName").GetString());
        Assert.True(File.Exists(Path.Combine(host.StorageRoot, Instance, fileName)));
        Assert.True(File.Exists(Path.Combine(host.StorageRoot, Instance, expectedSecondName)));
    }

    [Fact]
    public async Task Endpoint_RejectsHashMismatchAndLeavesNoFileOrTemp()
    {
        await using var host = await ApiTestHost.CreateAsync();
        var backupId = Guid.NewGuid();

        var response = await host.SendAsync(
            Instance,
            ApiKey,
            backupId,
            Encoding.UTF8.GetBytes("isi"),
            fileName: "billing.sql",
            overrideSha256: new string('0', 64));

        Assert.Equal(StatusCodes.Status400BadRequest, response.StatusCode);
        Assert.False(Directory.Exists(Path.Combine(host.StorageRoot, Instance)));
        Assert.Empty(Directory.GetFiles(Path.Combine(host.StorageRoot, ".tmp")));
    }

    [Fact]
    public async Task Endpoint_RejectsSameBackupIdWithDifferentContent()
    {
        await using var host = await ApiTestHost.CreateAsync();
        var backupId = Guid.NewGuid();
        var first = await host.SendAsync(Instance, ApiKey, backupId, Encoding.UTF8.GetBytes("pertama"), "billing.sql");
        var conflict = await host.SendAsync(Instance, ApiKey, backupId, Encoding.UTF8.GetBytes("berbeda"), "billing.sql");

        Assert.Equal(StatusCodes.Status201Created, first.StatusCode);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        Assert.Equal("pertama", await File.ReadAllTextAsync(Path.Combine(host.StorageRoot, Instance, "billing.sql")));
    }

    [Fact]
    public async Task Endpoint_RejectsTraversalFileName()
    {
        await using var host = await ApiTestHost.CreateAsync();
        var response = await host.SendAsync(Instance, ApiKey, Guid.NewGuid(), Encoding.UTF8.GetBytes("isi"), "../evil.sql");

        Assert.Equal(StatusCodes.Status400BadRequest, response.StatusCode);
        Assert.False(File.Exists(Path.Combine(host.StorageRoot, "evil.sql")));
        Assert.False(File.Exists(Path.Combine(host.Root, "evil.sql")));
    }

    [Fact]
    public async Task Endpoint_RejectsFileLargerThanConfiguredLimit()
    {
        await using var host = await ApiTestHost.CreateAsync(maxUploadBytes: 32);
        var response = await host.SendAsync(Instance, ApiKey, Guid.NewGuid(), new byte[64], "besar.sql");

        Assert.Equal(StatusCodes.Status413PayloadTooLarge, response.StatusCode);
        Assert.False(Directory.Exists(Path.Combine(host.StorageRoot, Instance)));
        Assert.Empty(Directory.GetFiles(Path.Combine(host.StorageRoot, ".tmp")));
    }

    [Fact]
    public async Task Endpoint_RejectsExtraSections()
    {
        await using var host = await ApiTestHost.CreateAsync();
        var response = await host.SendAsync(Instance, ApiKey, Guid.NewGuid(), Encoding.UTF8.GetBytes("isi"), "billing.sql", extraPart: true);

        Assert.Equal(StatusCodes.Status400BadRequest, response.StatusCode);
        Assert.False(Directory.Exists(Path.Combine(host.StorageRoot, Instance)));
    }
}

internal sealed class ApiTestHost : IAsyncDisposable
{
    private ApiTestHost(string root, BackupFileStore store, BackupUploadEndpoint endpoint)
    {
        Root = root;
        Store = store;
        StorageRoot = store.StorageRoot;
        Endpoint = endpoint;
    }

    public string Root { get; }
    public string StorageRoot { get; }
    public BackupFileStore Store { get; }
    public BackupUploadEndpoint Endpoint { get; }

    public static async Task<ApiTestHost> CreateAsync(long maxUploadBytes = 1024 * 1024)
    {
        var root = Path.Combine(Path.GetTempPath(), "dbackup-webapi-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var configuration = new WebApiConfiguration(
            InstanceKeyRegistry.FromDotEnv(new Dictionary<string, string>
            {
                ["VIOVERA_KEY"] = "kunci-viovera-rahasia",
                ["ACME_KEY"] = "kunci-acme-rahasia"
            }),
            Path.Combine(root, "uploads"),
            maxUploadBytes);
        var store = new BackupFileStore(configuration.StorageRoot);
        await store.InitializeAsync();
        var endpoint = new BackupUploadEndpoint(configuration, store, NullLogger<BackupUploadEndpoint>.Instance);
        return new ApiTestHost(root, store, endpoint);
    }

    public async Task<ApiResponse> SendAsync(
        string? instance,
        string? apiKey,
        Guid backupId,
        byte[] content,
        string fileName = "billing.sql",
        string? overrideSha256 = null,
        bool extraPart = false)
    {
        var metadata = new BackupUploadMetadata(
            backupId,
            Guid.NewGuid(),
            "Billing Harian",
            fileName,
            DateTimeOffset.UtcNow,
            content.Length,
            overrideSha256 ?? Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant());

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(JsonSerializer.Serialize(metadata, UploadProtocol.JsonOptions), Encoding.UTF8, "application/json"), UploadProtocol.MetadataField);
        var fileContent = new ByteArrayContent(content);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(fileContent, UploadProtocol.FileField, fileName);
        if (extraPart)
        {
            form.Add(new StringContent("lain"), "extra");
        }

        using var body = new MemoryStream();
        await form.CopyToAsync(body);
        body.Position = 0;

        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("backup.example.test");
        context.Request.Path = UploadProtocol.BackupsPath;
        context.Request.ContentType = form.Headers.ContentType!.ToString();
        context.Request.ContentLength = body.Length;
        context.Request.Body = body;
        if (instance is not null)
        {
            context.Request.Headers[UploadProtocol.InstanceHeader] = instance;
        }

        if (apiKey is not null)
        {
            context.Request.Headers[UploadProtocol.ApiKeyHeader] = apiKey;
        }

        context.Response.Body = new MemoryStream();
        await Endpoint.HandleAsync(context, CancellationToken.None);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
        var responseBody = await reader.ReadToEndAsync();
        return new ApiResponse(context.Response.StatusCode, responseBody);
    }

    public ValueTask DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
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

        return ValueTask.CompletedTask;
    }
}

internal sealed record ApiResponse(int StatusCode, string Body);
