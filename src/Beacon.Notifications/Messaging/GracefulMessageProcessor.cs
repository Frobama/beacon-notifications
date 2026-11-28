namespace Beacon.Notifications.Messaging;

public sealed class GracefulMessageProcessor(TimeSpan drainTimeout)
{
    public async Task ProcessAsync(
        Func<CancellationToken, Task> processMessage,
        CancellationToken shutdownToken)
    {
        using var processing = new CancellationTokenSource();
        using var registration = shutdownToken.Register(() => processing.CancelAfter(drainTimeout));
        await processMessage(processing.Token);
    }
}
