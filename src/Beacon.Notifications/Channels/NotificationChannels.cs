using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Beacon.Notifications.Channels;

public sealed class ChannelSettings
{
    public string Type { get; set; } = "log";

    public string WebhookUrl { get; set; } = "";
}

public sealed class LogNotificationChannel(ILogger<LogNotificationChannel> logger) : INotificationChannel
{
    public string Name => "log";

    public Task<bool> SendAsync(string message, CancellationToken cancellationToken)
    {
        logger.LogInformation("Notification: {NotificationMessage}", message);
        return Task.FromResult(true);
    }
}

public sealed class WebhookNotificationChannel(
    IHttpClientFactory httpClientFactory,
    IOptions<ChannelSettings> options,
    ILogger<WebhookNotificationChannel> logger) : INotificationChannel
{
    private readonly string _type = options.Value.Type.ToLowerInvariant();
    private readonly string _webhookUrl = options.Value.WebhookUrl;

    public string Name => _type;

    public async Task<bool> SendAsync(string message, CancellationToken cancellationToken)
    {
        var payload = _type == "discord"
            ? new Dictionary<string, string> { ["content"] = message }
            : new Dictionary<string, string> { ["text"] = message };

        try
        {
            using var response = await httpClientFactory.CreateClient(nameof(WebhookNotificationChannel))
                .PostAsJsonAsync(_webhookUrl, payload, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            logger.LogWarning(
                "Notification webhook returned HTTP {StatusCode}",
                (int)response.StatusCode);
            return false;
        }
        catch (HttpRequestException exception)
        {
            logger.LogWarning(exception, "Could not deliver notification webhook");
            return false;
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Notification webhook timed out");
            return false;
        }
    }
}
