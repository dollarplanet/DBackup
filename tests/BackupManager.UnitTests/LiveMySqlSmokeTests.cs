using BackupManager.Application;
using BackupManager.Domain;
using BackupManager.Infrastructure;
using BackupManager.Infrastructure.Dumps;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BackupManager.UnitTests;

/// <summary>
/// Smoke test opsional terhadap server MySQL/MariaDB nyata. Aktifkan dengan environment variable:
/// DBACKUP_SMOKE_HOST, DBACKUP_SMOKE_PORT, DBACKUP_SMOKE_USER, DBACKUP_SMOKE_PASSWORD, DBACKUP_SMOKE_DB.
/// </summary>
public class LiveMySqlSmokeTests
{
    [Fact]
    public async Task EndToEnd_TestConnectionLoadTablesAndRealDump()
    {
        var host = Environment.GetEnvironmentVariable("DBACKUP_SMOKE_HOST");
        var portText = Environment.GetEnvironmentVariable("DBACKUP_SMOKE_PORT");
        var user = Environment.GetEnvironmentVariable("DBACKUP_SMOKE_USER");
        var password = Environment.GetEnvironmentVariable("DBACKUP_SMOKE_PASSWORD");
        var database = Environment.GetEnvironmentVariable("DBACKUP_SMOKE_DB");
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(portText) || string.IsNullOrWhiteSpace(user) ||
            password is null || string.IsNullOrWhiteSpace(database))
        {
            return;
        }

        var toolPath = FindBundledTool();
        if (toolPath is null)
        {
            return;
        }

        await using var ctx = await TestContext.CreateAsync();
        ctx.Metadata.Tables = ["users", "orders", "invoices"];
        var profile = ctx.NewProfile("Smoke Billing", tables: ["users", "orders"]);
        profile.Host = host;
        profile.Port = int.Parse(portText);
        profile.Username = user;
        profile.DatabaseName = database;
        profile.TlsMode = TlsMode.Preferred;
        if (string.IsNullOrEmpty(password))
        {
            profile.HasPassword = false;
            await ctx.AddProfileAsync(profile, password: null);
        }
        else
        {
            await ctx.AddProfileAsync(profile, password);
        }

        var settings = new FakeSettingsService { Value = new AppSettings { DumpToolPath = toolPath, GlobalParallelism = 2 } };
        var metadata = new MySqlMetadataService(NullLogger<MySqlMetadataService>.Instance);
        var toolService = new DumpToolService(settings, NullLogger<DumpToolService>.Instance);
        var runner = new DumpProcessRunner(NullLogger<DumpProcessRunner>.Instance);
        var connectionService = new ConnectionService(metadata, ctx.Secrets, settings, NullLogger<ConnectionService>.Instance);
        var draft = ProfileDraft.FromProfile(profile);

        var testResult = await connectionService.TestConnectionAsync(draft, CancellationToken.None);
        Assert.True(testResult.Success, testResult.Message);
        Assert.Contains("MariaDB", testResult.Message + " " + testResult.Flavor);

        var tables = await connectionService.LoadTablesAsync(draft, CancellationToken.None);
        Assert.True(tables.Success, tables.Message);
        Assert.Contains("users", tables.Tables);
        Assert.Contains("orders", tables.Tables);

        var wrongDraft = ProfileDraft.FromProfile(profile);
        wrongDraft.NewPassword = "password-salah";
        var wrong = await connectionService.TestConnectionAsync(wrongDraft, CancellationToken.None);
        Assert.False(wrong.Success);
        Assert.DoesNotContain("password-salah", wrong.Message);

        var coordinator = new BackupCoordinator(
            ctx.ProfileRepository,
            ctx.RunRepository,
            ctx.Secrets,
            metadata,
            toolService,
            runner,
            settings,
            NullLogger<BackupCoordinator>.Instance,
            ctx.Time);

        var run = await coordinator.RunAsync(profile.Id, TriggerType.Manual);

        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.NotNull(run.OutputPath);
        Assert.True(File.Exists(run.OutputPath));
        Assert.True(run.OutputBytes > 0);
        var content = await File.ReadAllTextAsync(run.OutputPath!);
        Assert.Contains("CREATE TABLE `users`", content);
        Assert.Contains("CREATE TABLE `orders`", content);
        Assert.Contains("0xDEADBEEF", content);
        Assert.DoesNotContain("CREATE TABLE `invoices`", content);
        Assert.Empty(Directory.GetFiles(ctx.OutputDir, "*.dbup.partial"));

        var stored = await ctx.RunRepository.GetByIdAsync(run.Id, CancellationToken.None);
        Assert.Equal(RunStatus.Succeeded, stored!.Status);
        var resolvedTool = await toolService.ResolveAsync(CancellationToken.None);
        Assert.Equal("MySQL", resolvedTool.Flavor);
        Assert.Equal("8.4.13", resolvedTool.Version);

        // Password tidak boleh ada di database SQLite lokal.
        if (!string.IsNullOrEmpty(password))
        {
            var dbBytes = await File.ReadAllTextAsync(ctx.Factory.DatabasePath);
            Assert.DoesNotContain(password, dbBytes);
        }
    }

    private static string? FindBundledTool()
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "tools", "linux-x64", "mysqldump");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        return null;
    }
}
