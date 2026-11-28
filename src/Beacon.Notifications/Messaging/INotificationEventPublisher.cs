using Beacon.Common.V1;
using Beacon.Notifications.Models;

namespace Beacon.Notifications.Messaging;

public interface INotificationEventPublisher
{
    Task PublishNotificationSentAsync(
        string incidentId,
        OnCallPerson recipient,
        string channel,
        bool success,
        CancellationToken cancellationToken);

    Task PublishEscalationTriggeredAsync(
        string incidentId,
        int fromLevel,
        int toLevel,
        IReadOnlyCollection<OnCallPerson> recipients,
        CancellationToken cancellationToken);
}
