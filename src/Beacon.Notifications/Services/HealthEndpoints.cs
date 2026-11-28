using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Builder;

namespace Beacon.Notifications.Services;

public static class HealthEndpoints
{
    public static IEndpointRouteBuilder MapBeaconHealthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/livez", () => Results.Text("alive"));
        endpoints.MapGet(
            "/readyz",
            async (ReadinessProbe readinessProbe, CancellationToken cancellationToken) =>
            {
                var status = await readinessProbe.CheckAsync(cancellationToken);
                return status.Ready
                    ? Results.Text("ready")
                    : Results.Text(
                        $"unavailable: {string.Join(", ", status.UnavailableDependencies)}",
                        statusCode: StatusCodes.Status503ServiceUnavailable);
            });
        return endpoints;
    }
}
