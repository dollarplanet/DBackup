using BackupManager.Contracts;
using BackupManager.WebApi;

var builder = WebApplication.CreateBuilder(args);
var configuration = WebApiConfiguration.Load(builder.Environment.ContentRootPath);

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = configuration.MaxRequestBodyBytes;
});
builder.Services.AddSingleton(configuration);
builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
builder.Services.AddSingleton(sp => new BackupFileStore(
    configuration.StorageRoot,
    sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<BackupUploadEndpoint>();

var app = builder.Build();
var version = AppVersion.GetDisplayVersion(typeof(Program).Assembly);
app.Logger.LogInformation("DBackup Web API versi {Version} dimulai.", version);

await app.Services.GetRequiredService<BackupFileStore>().InitializeAsync();
if (configuration.Keys.Count == 0)
{
    app.Logger.LogWarning("Tidak ada API key instance yang ditemukan di .env. Semua upload akan ditolak.");
}
else
{
    app.Logger.LogInformation("DBackup Web API siap. Version={Version} Instance={InstanceCount} StorageRoot={StorageRoot} MaxUploadBytes={MaxUploadBytes}",
        version, configuration.Keys.Count, configuration.StorageRoot, configuration.MaxUploadBytes);
}

app.MapGet(UploadProtocol.HealthPath, () => Results.Json(new { status = "ok" }));
app.MapPost(UploadProtocol.BackupsPath, (HttpContext context, BackupUploadEndpoint endpoint, CancellationToken ct) =>
    endpoint.HandleAsync(context, ct));

app.Run();

public partial class Program;
