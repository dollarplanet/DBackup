using BackupManager.Application;
using BackupManager.Domain;
using BackupManager.Presentation;
using BackupManager.Presentation.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BackupManager.UnitTests;

internal sealed class FakeNavigationService : INavigationService
{
    public Task ShowDashboardAsync() => Task.CompletedTask;
    public Task OpenProfileFormAsync(Guid? profileId) => Task.CompletedTask;
    public Task OpenHistoryAsync(Guid profileId) => Task.CompletedTask;
    public Task ShowSettingsAsync() => Task.CompletedTask;
}

internal sealed class FakePlatformDialogService : IPlatformDialogService
{
    public Task<string?> PickFolderAsync(string? startPath) => Task.FromResult<string?>(null);
    public Task<string?> PickFileAsync(string title, string? startPath, bool executableOnly) => Task.FromResult<string?>(null);
    public Task OpenFolderAsync(string? fileOrFolderPath) => Task.CompletedTask;
    public Task CopyTextAsync(string text) => Task.CompletedTask;
}

internal sealed class FakeBackupCoordinator : IBackupCoordinator
{
    public event EventHandler<BackupProgress>? ProgressChanged
    {
        add { }
        remove { }
    }

    public bool HasActiveRuns => false;
    public int ActiveCount => 0;
    public IReadOnlyList<ActiveBackupInfo> GetActive() => [];
    public Task<BackupRun> RunAsync(Guid profileId, TriggerType trigger, CancellationToken ct = default)
        => throw new NotSupportedException();
    public Task CancelAsync(Guid runId, CancellationToken ct = default) => Task.CompletedTask;
    public int CancelAll() => 0;
}

public class SettingsCloudApiKeyViewModelTests
{
    private static (SettingsViewModel Vm, FakeSecretStore Secrets, FakeSettingsService Settings) CreateViewModel(bool withStoredKey)
    {
        var secrets = new FakeSecretStore();
        if (withStoredKey)
        {
            secrets.Secrets[CloudUploadSettings.ApiKeySecretRef] = "key-lama";
        }

        var settings = new FakeSettingsService
        {
            Value = new AppSettings
            {
                CloudApiBaseUrl = "https://backup.example.test",
                CloudInstanceName = "VIOVERA"
            }
        };
        var vm = new SettingsViewModel(
            settings,
            secrets,
            new FakeDumpToolService(),
            new FakeScheduler(),
            new FakeBackupCoordinator(),
            new FakeNavigationService(),
            new FakePlatformDialogService(),
            new FakeAutoStartService(),
            new AppVersionInfo("0.1.0"),
            NullLogger<SettingsViewModel>.Instance);
        return (vm, secrets, settings);
    }

    [Fact]
    public async Task NoStoredKey_ShowsFieldAndSavingStoresKeyThenHidesField()
    {
        var (vm, secrets, _) = CreateViewModel(withStoredKey: false);
        await vm.InitializeAsync();

        Assert.True(vm.ShowCloudApiKeyField);
        Assert.False(vm.CanReplaceCloudApiKey);
        Assert.False(vm.CanDeleteCloudApiKey);

        vm.CloudApiKeyInput = "key-baru";
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.False(vm.HasError);
        Assert.Equal("key-baru", secrets.Secrets[CloudUploadSettings.ApiKeySecretRef]);
        Assert.True(vm.HasStoredCloudApiKey);
        Assert.False(vm.ShowCloudApiKeyField);
        Assert.True(vm.CanReplaceCloudApiKey);
        Assert.True(vm.CanDeleteCloudApiKey);
        Assert.Equal(string.Empty, vm.CloudApiKeyInput);
    }

    [Fact]
    public async Task StoredKey_HidesFieldUntilReplaceClickedAndCancelRestoresHiddenState()
    {
        var (vm, _, _) = CreateViewModel(withStoredKey: true);
        await vm.InitializeAsync();

        Assert.False(vm.ShowCloudApiKeyField);
        Assert.True(vm.CanReplaceCloudApiKey);
        Assert.True(vm.CanDeleteCloudApiKey);

        vm.StartReplaceCloudApiKeyCommand.Execute(null);
        Assert.True(vm.ShowCloudApiKeyField);
        Assert.True(vm.ShowCancelReplaceCloudApiKey);
        Assert.False(vm.CanReplaceCloudApiKey);
        Assert.False(vm.CanDeleteCloudApiKey);

        vm.CancelReplaceCloudApiKeyCommand.Execute(null);
        Assert.False(vm.ShowCloudApiKeyField);
        Assert.True(vm.CanReplaceCloudApiKey);
        Assert.True(vm.CanDeleteCloudApiKey);
        Assert.Equal(string.Empty, vm.CloudApiKeyInput);
    }

    [Fact]
    public async Task Replace_PersistsNewKeyAndHidesField_EmptyReplaceIsRejected()
    {
        var (vm, secrets, settings) = CreateViewModel(withStoredKey: true);
        await vm.InitializeAsync();
        vm.StartReplaceCloudApiKeyCommand.Execute(null);

        await vm.SaveCommand.ExecuteAsync(null);
        Assert.True(vm.HasError);
        Assert.Contains("API key baru wajib diisi", vm.ErrorMessage);
        Assert.Equal("key-lama", secrets.Secrets[CloudUploadSettings.ApiKeySecretRef]);
        Assert.True(vm.ShowCloudApiKeyField);

        vm.CloudApiKeyInput = "key-baru";
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.False(vm.HasError);
        Assert.Equal("key-baru", secrets.Secrets[CloudUploadSettings.ApiKeySecretRef]);
        Assert.False(vm.ShowCloudApiKeyField);
        Assert.False(vm.IsReplacingCloudApiKey);
        Assert.Equal("VIOVERA", settings.Value.CloudInstanceName);
    }

    [Fact]
    public async Task DeleteKey_RequiresConfirmationThenRemovesKeyAndShowsField()
    {
        var (vm, secrets, _) = CreateViewModel(withStoredKey: true);
        await vm.InitializeAsync();

        vm.RequestDeleteCloudApiKeyCommand.Execute(null);
        Assert.True(vm.IsDeleteCloudApiKeyConfirmVisible);
        Assert.True(secrets.Secrets.ContainsKey(CloudUploadSettings.ApiKeySecretRef));

        vm.CancelDeleteCloudApiKeyCommand.Execute(null);
        Assert.False(vm.IsDeleteCloudApiKeyConfirmVisible);
        Assert.True(secrets.Secrets.ContainsKey(CloudUploadSettings.ApiKeySecretRef));

        vm.RequestDeleteCloudApiKeyCommand.Execute(null);
        await vm.ConfirmDeleteCloudApiKeyCommand.ExecuteAsync(null);

        Assert.False(vm.HasError);
        Assert.True(vm.HasSuccess);
        Assert.False(vm.IsDeleteCloudApiKeyConfirmVisible);
        Assert.False(vm.HasStoredCloudApiKey);
        Assert.True(vm.ShowCloudApiKeyField);
        Assert.False(vm.CanReplaceCloudApiKey);
        Assert.False(vm.CanDeleteCloudApiKey);
        Assert.False(secrets.Secrets.ContainsKey(CloudUploadSettings.ApiKeySecretRef));
    }

    [Fact]
    public async Task DeleteFailure_ShowsErrorAndKeepsStoredKey()
    {
        var (vm, secrets, _) = CreateViewModel(withStoredKey: true);
        await vm.InitializeAsync();
        secrets.Available = false;

        vm.RequestDeleteCloudApiKeyCommand.Execute(null);
        await vm.ConfirmDeleteCloudApiKeyCommand.ExecuteAsync(null);

        Assert.True(vm.HasError);
        Assert.Contains("API key gagal dihapus", vm.ErrorMessage);
        Assert.True(vm.HasStoredCloudApiKey);
        Assert.True(secrets.Secrets.ContainsKey(CloudUploadSettings.ApiKeySecretRef));
    }
}
