using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;
using BackupManager.App.Services;
using BackupManager.App.Views;
using BackupManager.Application;
using BackupManager.Contracts;
using BackupManager.Infrastructure;
using BackupManager.Presentation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;

namespace BackupManager.App;

public partial class App : Avalonia.Application
{
    private IHost? _host;
    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private MainWindow? _window;
    private MainViewModel? _mainViewModel;
    private TrayIcons? _trayIcons;
    private TrayIcon? _trayIcon;

    internal static SingleInstance? SingleInstance { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktop = desktop;
            var paths = new AppPaths();
            paths.EnsureDirectories();

            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Information()
                .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
                .MinimumLevel.Override("Quartz", LogEventLevel.Warning)
                .Enrich.FromLogContext()
                .WriteTo.File(
                    Path.Combine(paths.LogsDirectory, "dbackup-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 7,
                    fileSizeLimitBytes: 10_000_000,
                    rollOnFileSizeLimit: true,
                    shared: true,
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
                .CreateLogger();

            var builder = Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();
            builder.Services.AddSerilog(Log.Logger, dispose: false);
            builder.Services.AddSingleton<IAppPaths>(paths);
            builder.Services.AddSingleton(new AppVersionInfo(AppVersion.GetDisplayVersion(typeof(App).Assembly)));
            builder.Services.AddApplication();
            builder.Services.AddInfrastructure(paths);
            builder.Services.AddSingleton<IUiDispatcher, AvaloniaUiDispatcher>();
            builder.Services.AddSingleton<TopLevelAccessor>();
            builder.Services.AddSingleton<IPlatformDialogService, AvaloniaPlatformDialogService>();
            builder.Services.AddSingleton<MainViewModel>();
            builder.Services.AddSingleton<INavigationService>(sp => sp.GetRequiredService<MainViewModel>());

            _host = builder.Build();
            try
            {
                _host.StartAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Log.Fatal(ex, "Aplikasi gagal memulai host.");
            }

            if (OperatingSystem.IsLinux())
            {
                RemoveLegacyLinuxAutoStart();
            }

            var settingsService = _host.Services.GetRequiredService<IAppSettingsService>();
            var initialSettings = LoadSettingsSafe(settingsService);
            var trayModeRequested = OperatingSystem.IsWindows() && (initialSettings?.TrayModeEnabled ?? false);

            var mainViewModel = _host.Services.GetRequiredService<MainViewModel>();
            _mainViewModel = mainViewModel;
            var windowStateStore = _host.Services.GetRequiredService<WindowStateStore>();
            var window = new MainWindow { DataContext = mainViewModel };
            _window = window;
            window.InitializeWindowPlacement(windowStateStore.Load(), windowStateStore.Save);
            _host.Services.GetRequiredService<TopLevelAccessor>().TopLevel = window;
            window.BindViewModel(mainViewModel);
            desktop.MainWindow = trayModeRequested ? null : window;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            window.Closed += (_, _) => desktop.Shutdown();
            ApplyTrayModeSetting(trayModeRequested);

            settingsService.Changed += (_, _) =>
                Dispatcher.UIThread.Post(() => _ = RefreshTrayModeAsync(settingsService));

            desktop.Exit += (_, _) =>
            {
                try
                {
                    var shutdownSeconds = 60;
                    try
                    {
                        var settings = _host.Services.GetRequiredService<IAppSettingsService>().GetAsync(CancellationToken.None).GetAwaiter().GetResult();
                        shutdownSeconds = settings.ShutdownTimeoutSeconds;
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "Gagal membaca timeout shutdown; memakai nilai default.");
                    }

                    _host.StopAsync(TimeSpan.FromSeconds(shutdownSeconds + 5)).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Host berhenti dengan kesalahan.");
                }
                finally
                {
                    DisableTray();
                    Log.CloseAndFlush();
                }
            };

            SingleInstance?.Attach(ShowMainWindow);
            _ = mainViewModel.ShowDashboardAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static void RemoveLegacyLinuxAutoStart()
    {
        try
        {
            var xdgConfigHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            var configRoot = !string.IsNullOrWhiteSpace(xdgConfigHome) && Path.IsPathFullyQualified(xdgConfigHome)
                ? xdgConfigHome
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            var desktopFile = Path.Combine(configRoot, "autostart", "dbackup.desktop");
            if (File.Exists(desktopFile))
            {
                File.Delete(desktopFile);
                Log.Information("Entri autostart Linux lama dihapus: {Path}", desktopFile);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Gagal menghapus entri autostart Linux lama.");
        }
    }

    private static AppSettings? LoadSettingsSafe(IAppSettingsService settingsService)
    {
        try
        {
            return settingsService.GetAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Gagal membaca pengaturan Mode Tray; memakai mode jendela.");
            return null;
        }
    }

    private async Task RefreshTrayModeAsync(IAppSettingsService settingsService)
    {
        try
        {
            var settings = await settingsService.GetAsync(CancellationToken.None);
            ApplyTrayModeSetting(settings.TrayModeEnabled);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Gagal memuat ulang pengaturan Mode Tray.");
        }
    }

    private void ApplyTrayModeSetting(bool enabled)
    {
        enabled = OperatingSystem.IsWindows() && enabled;
        if (enabled)
        {
            _window?.SetTrayMode(true);
            if (EnableTray())
            {
                return;
            }

            Log.Warning("Mode Tray aktif tetapi ikon system tray tidak dapat dibuat; jendela ditampilkan.");
            _window?.SetTrayMode(false);
            ShowMainWindow();
            return;
        }

        _window?.SetTrayMode(false);
        DisableTray();
    }

    private bool EnableTray()
    {
        if (_trayIcon is not null)
        {
            return true;
        }

        try
        {
            var menu = new NativeMenu();
            var openItem = new NativeMenuItem("Buka DBackup");
            openItem.Click += (_, _) => ShowMainWindow();
            var exitItem = new NativeMenuItem("Keluar");
            exitItem.Click += (_, _) => RequestExitFromTray();
            menu.Items.Add(openItem);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(exitItem);

            var trayIcon = new TrayIcon
            {
                Icon = LoadTrayIcon(),
                ToolTipText = "DBackup",
                Menu = menu,
                IsVisible = true
            };
            trayIcon.Clicked += (_, _) => ShowMainWindow();

            if (_trayIcons is null)
            {
                _trayIcons = new TrayIcons();
                TrayIcon.SetIcons(this, _trayIcons);
            }

            _trayIcons.Add(trayIcon);
            _trayIcon = trayIcon;
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Gagal membuat ikon system tray.");
            return false;
        }
    }

    private void DisableTray()
    {
        if (_trayIcon is not null)
        {
            try
            {
                _trayIcon.IsVisible = false;
                _trayIcons?.Remove(_trayIcon);
                _trayIcon.Dispose();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Gagal menutup ikon system tray.");
            }

            _trayIcon = null;
        }

    }

    private void ShowMainWindow()
    {
        if (_window is null)
        {
            return;
        }

        if (_desktop is not null && _desktop.MainWindow is null)
        {
            _desktop.MainWindow = _window;
        }

        if (!_window.IsVisible)
        {
            _window.Show();
        }

        if (_window.WindowState == WindowState.Minimized)
        {
            _window.WindowState = WindowState.Normal;
        }

        _window.Activate();
    }

    private void RequestExitFromTray()
    {
        if (_window is null || _desktop is null)
        {
            return;
        }

        if (_mainViewModel is not null && _mainViewModel.HasActiveBackups)
        {
            ShowMainWindow();
            _mainViewModel.HandleCloseRequest();
            return;
        }

        if (_window.IsVisible)
        {
            _window.CloseForExit();
        }
        else
        {
            _desktop.Shutdown();
        }
    }

    private static WindowIcon LoadTrayIcon()
    {
        var assetPath = OperatingSystem.IsWindows()
            ? "avares://DBackup/Assets/icon.ico"
            : "avares://DBackup/Assets/icon.png";
        using var stream = AssetLoader.Open(new Uri(assetPath));
        return new WindowIcon(stream);
    }
}
