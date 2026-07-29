using Application.Interfaces;

namespace API.Services;

/// <summary>
/// Periodically pulls Bambu cloud <c>amsDetailMapping</c> onto running PrintJobs
/// (same source HA uses for print_weight). MQTT alone can miss grams when the
/// cloud API is rate-limited; this backfill retries every ~20s.
/// </summary>
public class CloudPrintUsageSyncService(
    IServiceScopeFactory scopeFactory,
    ILogger<CloudPrintUsageSyncService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(20);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let MQTT / DB settle after startup.
        try { await Task.Delay(TimeSpan.FromSeconds(8), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var processor = scope.ServiceProvider.GetRequiredService<IMqttMessageProcessor>();
                await processor.RefreshMissingCloudEstimatesAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Cloud print usage sync failed");
            }

            try { await Task.Delay(Interval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
