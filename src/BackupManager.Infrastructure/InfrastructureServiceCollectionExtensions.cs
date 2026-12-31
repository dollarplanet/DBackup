using BackupManager.Application;
using BackupManager.Infrastructure.Dumps;
using BackupManager.Infrastructure.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quartz;

namespace BackupManager.Infrastructure;

public static class InfrastructureServiceCollectionExtensions
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IAppPaths paths)
    {
        services.AddSingleton(paths);
        services.AddSingleton<WindowStateStore>();
        services.AddSingleton(sp => new SqliteConnectionFactory(paths.DatabasePath));
        services.AddSingleton<IProfileRepository, SqliteProfileRepository>();
        services.AddSingleton<IRunRepository, SqliteRunRepository>();
        services.AddSingleton<IAppSettingsRepository, SqliteSettingsRepository>();
        services.AddSingleton<IUploadJobRepository, SqliteUploadJobRepository>();
        services.AddSingleton<ICloudUploadClient>(sp =>
            new HttpCloudUploadClient(sp.GetRequiredService<ILogger<HttpCloudUploadClient>>()));
        services.AddSingleton<IMySqlMetadataService, MySqlMetadataService>();
        services.AddSingleton<IDumpToolService, DumpToolService>();
        services.AddSingleton<IDumpRunner, DumpProcessRunner>();
        services.AddSingleton<IAutoStartService, AutoStartService>();

        services.AddSingleton<ISecretStore>(sp =>
        {
            var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
            if (OperatingSystem.IsWindows())
            {
                return new WindowsCredentialStore(loggerFactory.CreateLogger<WindowsCredentialStore>());
            }

            if (OperatingSystem.IsLinux())
            {
                return new LinuxSecretServiceStore(loggerFactory.CreateLogger<LinuxSecretServiceStore>());
            }

            return new UnavailableSecretStore();
        });

        services.AddQuartz(builder =>
        {
            builder.ConfigureScheduler(options => options.InstanceName = "DBackupScheduler");
            builder.UseInMemoryStore(options => options.MisfireThreshold = TimeSpan.FromSeconds(30));
            builder.UseDefaultThreadPool(options => options.MaxConcurrency = 4);
            builder.AddJobType<BackupJob>(ServiceLifetime.Transient);
        });
        services.AddSingleton<IBackupScheduler, QuartzBackupScheduler>();
        services.AddHostedService<StartupHostedService>();
        services.AddHostedService<BackupUploadWorker>();
        return services;
    }
}
