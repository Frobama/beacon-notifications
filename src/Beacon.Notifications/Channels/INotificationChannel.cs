namespace Beacon.Notifications.Channels;

public interface INotificationChannel
{
    string Name { get; }

    Task<bool> SendAsync(string message, CancellationToken cancellationToken);
}
