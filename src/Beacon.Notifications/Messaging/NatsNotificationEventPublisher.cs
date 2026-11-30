using System.Text;
using Beacon.Events.V1;
using Beacon.Notifications.Models;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;

namespace Beacon.Notifications.Messaging;

public sealed class NatsNotificationEventPublisher(
    INatsConnection connection,
    ILogger<NatsNotificationEventPublisher> logger) : INotificationEventPublisher
{
    public Task PublishNotificationSentAsync(
        string incidentId,
        OnCallPerson recipient,
        string channel,
        bool success,
        CancellationToken cancellationToken) =>
        PublishAsync(
            "notification.sent",
            new NotificationSent
            {
                EventId = Guid.NewGuid().ToString(),
                OccurredAt = Timestamp.FromDateTime(DateTime.UtcNow),
                IncidentId = incidentId,
                UserId = recipient.UserId,
                Channel = channel,
                Success = success
            },
            cancellationToken);

    public Task PublishEscalationTriggeredAsync(
        string incidentId,
        int fromLevel,
        int toLevel,
        IReadOnlyCollection<OnCallPerson> recipients,
        CancellationToken cancellationToken) =>
        PublishAsync(
            "escalation.triggered",
            new EscalationTriggered
            {
                EventId = Guid.NewGuid().ToString(),
                OccurredAt = Timestamp.FromDateTime(DateTime.UtcNow),
                IncidentId = incidentId,
                FromLevel = fromLevel,
                ToLevel = toLevel,
                NotifiedUserIds = { recipients.Select(person => person.UserId) }
            },
            cancellationToken);

    private async Task PublishAsync<TMessage>(
        string subject,
        TMessage message,
        CancellationToken cancellationToken)
        where TMessage : IMessage<TMessage>
    {
        var json = JsonFormatter.Default.Format(message);
        try
        {
            await connection.PublishAsync(
                subject,
                Encoding.UTF8.GetBytes(json),
                cancellationToken: cancellationToken);
        }
        catch (NatsException exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "Could not publish NATS event {Subject}", subject);
        }
    }
}
