using Beacon.Notifications.Persistence;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Beacon.Notifications.Persistence;

public sealed class DemoDataSeeder(
    INotificationRepository repository,
    ILogger<DemoDataSeeder> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await repository.EnsureIndexesAsync(stoppingToken);
                await repository.SeedDemoDataAsync(DateTime.UtcNow, stoppingToken);
                logger.LogInformation("MongoDB indexes verified and demo data initialized when required");
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Could not initialize MongoDB indexes and demo data; retrying shortly");
            }

            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }
}
