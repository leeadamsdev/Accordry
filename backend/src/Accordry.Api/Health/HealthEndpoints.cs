using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Accordry.Api.Health;

internal static class HealthEndpoints
{
    public static void MapHealthEndpoints(this WebApplication app)
    {
        RouteGroupBuilder health = app.MapGroup("/health").WithTags("Health").AllowAnonymous().DisableHttpMetrics();
        health.MapGet("/live", (HttpContext context) => HealthResponse(context, HealthStatus.Healthy))
            .WithName("GetLiveness")
            .WithSummary("Check that the API process can respond without querying dependencies.")
            .Produces<string>(StatusCodes.Status200OK, "text/plain");
        health.MapGet("/ready", ReadinessAsync)
            .WithName("GetReadiness")
            .WithSummary("Check the running host, database access, shared Data Protection key ring and Redis.")
            .Produces<string>(StatusCodes.Status200OK, "text/plain")
            .Produces<string>(StatusCodes.Status503ServiceUnavailable, "text/plain");
    }

    private static async Task<ContentHttpResult> ReadinessAsync(HttpContext context, HealthCheckService checks, CancellationToken token)
    {
        HealthReport report = await checks.CheckHealthAsync(token);
        return HealthResponse(context, report.Status);
    }

    private static ContentHttpResult HealthResponse(HttpContext context, HealthStatus status)
    {
        context.Response.Headers.CacheControl = "no-store, no-cache";
        context.Response.Headers.Pragma = "no-cache";
        context.Response.Headers.Expires = "Thu, 01 Jan 1970 00:00:00 GMT";
        int code = status == HealthStatus.Unhealthy ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status200OK;
        return TypedResults.Text(status.ToString(), statusCode: code);
    }
}
