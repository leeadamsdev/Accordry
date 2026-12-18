using Microsoft.Extensions.Diagnostics.HealthChecks;
using StackExchange.Redis;

namespace Accordry.Api.Health;

internal sealed class RedisReadinessCheck(IDatabase redis) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        try
        {
            await redis.PingAsync().WaitAsync(cancellationToken);
            return HealthCheckResult.Healthy();
        }
        catch (Exception error) when (error is RedisException or TimeoutException)
        {
            return HealthCheckResult.Unhealthy("Redis unavailable.");
        }
    }
}
