using BackupManager.Application;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BackupManager.Infrastructure;

public sealed class BackupUploadWorker : BackgroundService
{
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(1);
    private readonly BackupUploadProcessor _processor;
    private readonly ILogger<BackupUploadWorker> _logger;

    public BackupUploadWorker(BackupUploadProcessor processor, ILogger<BackupUploadWorker> logger)
    {
        _processor = processor;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var processed = 0;
            try
            {
                processed = await _processor.ProcessDueAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Pemrosesan antrean upload mengalami kesalahan tak terduga.");
            }

            if (processed > 0)
            {
                continue;
            }

            try
            {
                await Task.Delay(IdleDelay, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
