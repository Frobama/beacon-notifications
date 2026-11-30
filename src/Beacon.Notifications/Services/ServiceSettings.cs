namespace Beacon.Notifications.Services;

public sealed class NatsSettings
{
    public string Url { get; set; } = "nats://localhost:4222";
}

public sealed class MongoSettings
{
    public string ConnectionString { get; set; } = "";

    public string Database { get; set; } = "notifications";
}

public sealed class EscalationSettings
{
    public int PollIntervalSeconds { get; set; } = 5;
}

public sealed class HostShutdownSettings
{
    public int ShutdownTimeoutSeconds { get; set; } = 30;

    public int WorkerDrainTimeoutSeconds { get; set; } = 20;
}
