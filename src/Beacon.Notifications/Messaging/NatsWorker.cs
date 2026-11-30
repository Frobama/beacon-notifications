using System.Text;
using Beacon.Events.V1;
using Beacon.Notifications.Services;
using Google.Protobuf;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;

namespace Beacon.Notifications.Messaging;

public sealed class NatsWorker(
    INatsConnection connection,
    EscalationService escalationService,
    NotificationRequestHandler requestHandler,
    GracefulMessageProcessor messageProcessor,
    ILogger<NatsWorker> logger) : BackgroundService
{
    private const string QueueGroup = "notifications";
    private static readonly TimeSpan ConnectionRetryDelay = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await connection.ConnectAsync();
                break;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(
                    exception,
                    "Could not connect to NATS; retrying in {RetryDelay}",
                    ConnectionRetryDelay);
                await Task.Delay(ConnectionRetryDelay, stoppingToken);
            }
        }

        stoppingToken.ThrowIfCancellationRequested();
        logger.LogInformation("Connected to NATS; consuming notification subjects");

        await Task.WhenAll(
            ConsumeEventAsync<IncidentOpened>(
                "incident.opened",
                (eventMessage, token) => escalationService.HandleIncidentOpenedAsync(eventMessage, token),
                stoppingToken),
            ConsumeEventAsync<IncidentAcknowledged>(
                "incident.acknowledged",
                (eventMessage, token) => escalationService.HandleIncidentAcknowledgedAsync(eventMessage, token),
                stoppingToken),
            ConsumeEventAsync<IncidentResolved>(
                "incident.resolved",
                (eventMessage, token) => escalationService.HandleIncidentResolvedAsync(eventMessage, token),
                stoppingToken),
            ConsumeRequestsAsync(
                "notifications.oncall.get",
                requestHandler.HandleOnCallAsync,
                stoppingToken),
            ConsumeRequestsAsync(
                "notifications.policies.list",
                requestHandler.HandlePoliciesAsync,
                stoppingToken),
            ConsumeRequestsAsync(
                "notifications.schedules.list",
                requestHandler.HandleSchedulesAsync,
                stoppingToken),
            ConsumeRequestsAsync(
                "notifications.teams.list",
                requestHandler.HandleTeamsAsync,
                stoppingToken),
            ConsumeRequestsAsync(
                "notifications.schedule.create",
                requestHandler.HandleCreateScheduleAsync,
                stoppingToken),
            ConsumeRequestsAsync(
                "notifications.escalation.force",
                requestHandler.HandleForceEscalationAsync,
                stoppingToken));
    }

    private async Task ConsumeEventAsync<TMessage>(
        string subject,
        Func<TMessage, CancellationToken, Task> handler,
        CancellationToken cancellationToken)
        where TMessage : IMessage<TMessage>, new()
    {
        await foreach (var message in connection.SubscribeAsync<byte[]>(
                           subject,
                           queueGroup: QueueGroup,
                           cancellationToken: cancellationToken))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await messageProcessor.ProcessAsync(
                    async processingToken =>
                    {
                        var json = message.Data is { Length: > 0 }
                            ? Encoding.UTF8.GetString(message.Data)
                            : "{}";
                        var parsed = new TMessage().Descriptor.Parser.ParseJson(json);
                        await handler((TMessage)parsed, processingToken);
                    },
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Could not process NATS event on {Subject}", subject);
            }
        }
    }

    private async Task ConsumeRequestsAsync(
        string subject,
        Func<NatsMsg<byte[]>, CancellationToken, Task> handler,
        CancellationToken cancellationToken)
    {
        await foreach (var message in connection.SubscribeAsync<byte[]>(
                           subject,
                           queueGroup: QueueGroup,
                           cancellationToken: cancellationToken))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await messageProcessor.ProcessAsync(
                    processingToken => handler(message, processingToken),
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Could not process NATS request on {Subject}", subject);
            }
        }
    }
}
