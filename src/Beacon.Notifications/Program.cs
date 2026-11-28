using Beacon.Notifications.Channels;
using Beacon.Notifications.Messaging;
using Beacon.Notifications.Persistence;
using Beacon.Notifications.Services;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using NATS.Client.Core;

var builder = Host.CreateApplicationBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole();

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
    .Validate(settings => settings.ShutdownTimeoutSeconds is >= 1 and <= 600, "HostOptions:ShutdownTimeoutSeconds must be between 1 and 600.")
    .ValidateOnStart();
builder.Services.AddOptions<HostOptions>().Configure<IOptions<HostShutdownSettings>>(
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
builder.Services.AddHttpClient();
builder.Services.AddSingleton<OnCallService>();
builder.Services.AddSingleton<INotificationEventPublisher, NatsNotificationEventPublisher>();
builder.Services.AddSingleton<NotificationRequestHandler>();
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

await builder.Build().RunAsync();
