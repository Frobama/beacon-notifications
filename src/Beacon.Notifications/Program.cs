using Beacon.Notifications.Channels;
using Beacon.Notifications.Messaging;
using Beacon.Notifications.Persistence;
using Beacon.Notifications.Services;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using NATS.Client.Core;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole();
builder.WebHost.UseUrls(
    builder.Configuration["Http:Url"] ?? "http://0.0.0.0:8080");

builder.Services
    .AddOptions<NatsSettings>()
    .Bind(builder.Configuration.GetSection("Nats"))
    .Validate(
        settings => Uri.TryCreate(settings.Url, UriKind.Absolute, out var url) &&
                    (url.Scheme == "nats" || url.Scheme == "tls"),
        "Nats:Url must be an absolute NATS URL.")
    .ValidateOnStart();

builder.Services
    .AddOptions<MongoSettings>()
    .Bind(builder.Configuration.GetSection("Mongo"))
    .Validate(settings => !string.IsNullOrWhiteSpace(settings.ConnectionString), "Mongo:ConnectionString is required.")
    .Validate(settings => !string.IsNullOrWhiteSpace(settings.Database), "Mongo:Database is required.")
    .ValidateOnStart();

builder.Services
    .AddOptions<ChannelSettings>()
    .Bind(builder.Configuration.GetSection("Channel"))
    .Validate(
        settings => string.Equals(settings.Type, "log", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(settings.Type, "discord", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(settings.Type, "slack", StringComparison.OrdinalIgnoreCase),
        "Channel:Type must be log, discord or slack.")
    .Validate(
        settings => string.Equals(settings.Type, "log", StringComparison.OrdinalIgnoreCase) ||
                    Uri.TryCreate(settings.WebhookUrl, UriKind.Absolute, out var webhook) &&
                    (webhook.Scheme == Uri.UriSchemeHttps || webhook.Scheme == Uri.UriSchemeHttp),
        "A valid Channel:WebhookUrl is required for Discord or Slack.")
    .ValidateOnStart();

builder.Services
    .AddOptions<EscalationSettings>()
    .Bind(builder.Configuration.GetSection("Escalation"))
    .Validate(settings => settings.PollIntervalSeconds is >= 1 and <= 3600, "Escalation:PollIntervalSeconds must be between 1 and 3600.")
    .ValidateOnStart();

builder.Services
    .AddOptions<HostShutdownSettings>()
    .Bind(builder.Configuration.GetSection("HostOptions"))
    .Validate(settings =>
        settings.ShutdownTimeoutSeconds is >= 2 and <= 600 &&
        settings.WorkerDrainTimeoutSeconds is >= 1 &&
        settings.WorkerDrainTimeoutSeconds < settings.ShutdownTimeoutSeconds,
        "Worker drain timeout must be at least one second and less than the shutdown timeout.")
    .ValidateOnStart();
builder.Services
    .AddOptions<HostOptions>()
    .Configure<IOptions<HostShutdownSettings>>(
        (hostOptions, settings) =>
            hostOptions.ShutdownTimeout = TimeSpan.FromSeconds(settings.Value.ShutdownTimeoutSeconds));

builder.Services.AddSingleton<IMongoClient>(services =>
    new MongoClient(services.GetRequiredService<IOptions<MongoSettings>>().Value.ConnectionString));
builder.Services.AddSingleton(services =>
    services.GetRequiredService<IMongoClient>()
        .GetDatabase(services.GetRequiredService<IOptions<MongoSettings>>().Value.Database));
builder.Services.AddSingleton<INotificationRepository, MongoNotificationRepository>();
builder.Services.AddSingleton<INatsConnection>(services =>
    new NatsConnection(new NatsOpts
    {
        Url = services.GetRequiredService<IOptions<NatsSettings>>().Value.Url,
        Name = "beacon-notifications",
        LoggerFactory = services.GetRequiredService<ILoggerFactory>()
    }));
builder.Services.AddSingleton<INatsHealthProbe, NatsHealthProbe>();
builder.Services.AddSingleton<ReadinessProbe>();
builder.Services.AddHttpClient();
builder.Services.AddSingleton<OnCallService>();
builder.Services.AddSingleton<INotificationEventPublisher, NatsNotificationEventPublisher>();
builder.Services.AddSingleton<NotificationRequestHandler>();
builder.Services.AddSingleton(services =>
    new GracefulMessageProcessor(TimeSpan.FromSeconds(
        services.GetRequiredService<IOptions<HostShutdownSettings>>().Value.WorkerDrainTimeoutSeconds)));
builder.Services.AddSingleton<EscalationService>();

builder.Services.AddSingleton<LogNotificationChannel>();
builder.Services.AddSingleton<WebhookNotificationChannel>();
builder.Services.AddSingleton<INotificationChannel>(services =>
{
    var type = services.GetRequiredService<IOptions<ChannelSettings>>().Value.Type;
    return type.Equals("log", StringComparison.OrdinalIgnoreCase)
        ? services.GetRequiredService<LogNotificationChannel>()
        : services.GetRequiredService<WebhookNotificationChannel>();
});

builder.Services.AddHostedService<DemoDataSeeder>();
builder.Services.AddHostedService<EscalationWorker>();
builder.Services.AddHostedService<NatsWorker>();

var app = builder.Build();
app.MapBeaconHealthEndpoints();
await app.RunAsync();
