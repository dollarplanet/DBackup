using BackupManager.Application;
using BackupManager.Infrastructure;
using BackupManager.Presentation;
using BackupManager.Presentation.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BackupManager.UnitTests;

public class TrayModeTests
{
    private static (SettingsViewModel Vm, FakeSettingsService Settings, FakeAutoStartService AutoStart) CreateSettingsViewModel(
        bool trayModeEnabled = false,
        bool autoStartEnabled = false)
    {
        var settings = new FakeSettingsService
        {
            Value = new AppSettings { TrayModeEnabled = trayModeEnabled }
        };
        var autoStart = new FakeAutoStartService { Enabled = autoStartEnabled };
        var vm = new SettingsViewModel(
            settings,
            new FakeSecretStore(),
            new FakeDumpToolService(),
            new FakeScheduler(),
            new FakeBackupCoordinator(),
            new FakeNavigationService(),
            new FakePlatformDialogService(),
            autoStart,
            new AppVersionInfo("0.1.0"),
            NullLogger<SettingsViewModel>.Instance);
        return (vm, settings, autoStart);
    }

    [Fact]
    public async Task SettingsService_RoundTripsTrayModeSetting()
    {
        await using var ctx = await TestContext.CreateAsync();
        var service = new SettingsService(ctx.SettingsRepository);

        await service.SaveAsync(new AppSettings { TrayModeEnabled = true }, CancellationToken.None);
        var loaded = await service.GetAsync(CancellationToken.None);
        Assert.True(loaded.TrayModeEnabled);

        await service.SaveAsync(new AppSettings { TrayModeEnabled = false }, CancellationToken.None);
        loaded = await service.GetAsync(CancellationToken.None);
        Assert.False(loaded.TrayModeEnabled);
    }

    [Fact]
    public async Task TrayModeOff_HidesAutoStartAndForcesItOff()
    {
        var (vm, settings, autoStart) = CreateSettingsViewModel(trayModeEnabled: true, autoStartEnabled: true);
        await vm.InitializeAsync();

        Assert.True(vm.ShowAutoStartOption);
        Assert.True(vm.AutoStartEnabled);
        Assert.True(autoStart.Enabled);

        vm.TrayModeEnabled = false;

        Assert.False(vm.ShowAutoStartOption);
        Assert.False(vm.AutoStartEnabled);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.False(vm.HasError);
        Assert.False(settings.Value.TrayModeEnabled);
        Assert.False(autoStart.Enabled);
        Assert.False(autoStart.Calls[^1]);
    }

    [Fact]
    public async Task TrayModeOn_AutoStartPersistsAndTurnsOffWithTrayMode()
    {
        var (vm, settings, autoStart) = CreateSettingsViewModel();
        await vm.InitializeAsync();

        Assert.False(vm.ShowAutoStartOption);
        Assert.False(vm.AutoStartEnabled);

        vm.TrayModeEnabled = true;
        Assert.True(vm.ShowAutoStartOption);
        Assert.False(vm.AutoStartEnabled);

        vm.AutoStartEnabled = true;
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.False(vm.HasError);
        Assert.True(settings.Value.TrayModeEnabled);
        Assert.True(autoStart.Enabled);
        Assert.True(autoStart.Calls[^1]);

        vm.TrayModeEnabled = false;
        Assert.False(vm.AutoStartEnabled);
        await vm.SaveCommand.ExecuteAsync(null);

        Assert.False(vm.HasError);
        Assert.False(settings.Value.TrayModeEnabled);
        Assert.False(autoStart.Enabled);
        Assert.False(autoStart.Calls[^1]);
    }

    [Fact]
    public async Task AutoStartFailure_RollsBackSettingsAndShowsError()
    {
        var (vm, settings, autoStart) = CreateSettingsViewModel();
        await vm.InitializeAsync();
        vm.TrayModeEnabled = true;
        vm.AutoStartEnabled = true;
        autoStart.Failure = new AutoStartException("Registry tidak dapat diakses.");

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.True(vm.HasError);
        Assert.Contains("autostart", vm.ErrorMessage);
        Assert.False(settings.Value.TrayModeEnabled);
        Assert.False(autoStart.Enabled);
        Assert.False(vm.TrayModeEnabled);
        Assert.False(vm.AutoStartEnabled);
    }

    [Fact]
    public async Task UnsupportedPlatform_HidesTraySectionAndForcesTrayModesOff()
    {
        var (vm, settings, autoStart) = CreateSettingsViewModel(trayModeEnabled: true, autoStartEnabled: true);
        autoStart.IsSupported = false;
        autoStart.UnsupportedReason = "Mode Tray dan autostart hanya tersedia di Windows.";

        await vm.InitializeAsync();

        Assert.False(vm.ShowTraySection);
        Assert.False(vm.TrayModeEnabled);
        Assert.False(vm.ShowAutoStartOption);
        Assert.False(vm.AutoStartEnabled);
        Assert.False(vm.IsAutoStartSupported);

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.False(vm.HasError);
        Assert.False(settings.Value.TrayModeEnabled);
        Assert.Empty(autoStart.Calls);
    }
}
