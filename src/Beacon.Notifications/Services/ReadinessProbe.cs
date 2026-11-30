using Beacon.Notifications.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NATS.Client.Core;

namespace Beacon.Notifications.Services;

public interface INatsHealthProbe
{
    Task<bool> CheckAsync(CancellationToken cancellationToken);
}

public sealed class NatsHealthProbe(
    INatsConnection connection,
    ILogger<NatsHealthProbe> logger) : INatsHealthProbe
{
    public async Task<bool> CheckAsync(CancellationToken cancellationToken)
    {
        if (connection.ConnectionState != NatsConnectionState.Open)
        {
            return false;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            await connection.PingAsync(timeout.Token);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("NATS readiness ping timed out");
            return false;
        }
        catch (NatsException exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "NATS readiness ping failed");
            return false;
        }
    }
}

public sealed record ReadinessStatus(bool Ready, IReadOnlyList<string> UnavailableDependencies);

public sealed class ReadinessProbe(
    INotificationRepository repository,
    INatsHealthProbe natsHealthProbe,
    ILogger<ReadinessProbe> logger)
{
    public async Task<ReadinessStatus> CheckAsync(CancellationToken cancellationToken)
    {
        var unavailable = new List<string>();
        try
        {
            if (!await repository.CheckHealthAsync(cancellationToken))
            {
                unavailable.Add("MongoDB");
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "MongoDB readiness check failed");
            unavailable.Add("MongoDB");
        }

        try
        {
            if (!await natsHealthProbe.CheckAsync(cancellationToken))
            {
                unavailable.Add("NATS");
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "NATS readiness check failed");
            unavailable.Add("NATS");
        }

        return new ReadinessStatus(unavailable.Count == 0, unavailable);
    }
}
