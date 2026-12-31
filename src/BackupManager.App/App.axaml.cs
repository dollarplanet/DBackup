using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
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

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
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

            var mainViewModel = _host.Services.GetRequiredService<MainViewModel>();
            var windowStateStore = _host.Services.GetRequiredService<WindowStateStore>();
            var window = new MainWindow { DataContext = mainViewModel };
            window.InitializeWindowPlacement(windowStateStore.Load(), windowStateStore.Save);
            _host.Services.GetRequiredService<TopLevelAccessor>().TopLevel = window;
            window.BindViewModel(mainViewModel);
            desktop.MainWindow = window;
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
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
                    Log.CloseAndFlush();
                }
            };

            _ = mainViewModel.ShowDashboardAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
