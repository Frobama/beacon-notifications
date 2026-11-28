using Beacon.Notifications.Persistence;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Beacon.Notifications.Persistence;

public sealed class DemoDataSeeder(
    INotificationRepository repository,
    ILogger<DemoDataSeeder> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await repository.EnsureIndexesAsync(cancellationToken);
        await repository.SeedDemoDataAsync(DateTime.UtcNow, cancellationToken);
        logger.LogInformation("MongoDB indexes verified and demo data initialized when required");
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
