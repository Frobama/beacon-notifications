using Beacon.Notifications.Messaging;
using Beacon.Notifications.Persistence;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Beacon.Notifications.Services;

public sealed class EscalationWorker(
    INotificationRepository repository,
    EscalationService escalationService,
    GracefulMessageProcessor messageProcessor,
    IOptions<EscalationSettings> options,
    ILogger<EscalationWorker> logger) : BackgroundService
{
    private readonly TimeSpan _pollInterval = TimeSpan.FromSeconds(options.Value.PollIntervalSeconds);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;
                var dueEscalations = await repository.GetDueEscalationsAsync(now, stoppingToken);
                foreach (var escalation in dueEscalations)
                {
                    if (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }

                    try
                    {
                        await messageProcessor.ProcessAsync(
                            processingToken => escalationService.ProcessDueEscalationAsync(
                                escalation.IncidentId,
                                now,
                                processingToken),
                            stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        logger.LogError(
                            exception,
                            "Failed to advance escalation for incident {IncidentId}",
                            escalation.IncidentId);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Escalation worker iteration failed");
            }

            await Task.Delay(_pollInterval, stoppingToken);
        }
    }
}
