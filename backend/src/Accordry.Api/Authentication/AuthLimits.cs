using System.Net;
using System.Security.Cryptography;
using System.Text;
using StackExchange.Redis;

namespace Accordry.Api.Authentication;

internal sealed class AuthLimits(IDatabase redis)
{
    public Task<int> CheckAddressAsync(IPAddress address, bool registration, CancellationToken token)
    {
        string operation = registration ? "register" : "login";
        RedisKey key = $"accordry:limit:v1:{operation}:{Digest(address.MapToIPv6().ToString())}";
        return EvaluateAsync(RedisScripts.RateLimit, key, registration ? 10 : 30, token);
    }

    public Task<int> CheckEmailAsync(string normalised, bool registration, CancellationToken token)
    {
        return registration
            ? EvaluateAsync(RedisScripts.RateLimit, $"accordry:limit:v1:signup:{Digest(normalised)}", 5, token)
            : EvaluateAsync(RedisScripts.LoginAttempts, LoginKey(normalised), "reserve", token);
    }

    public async Task ReleaseAsync(string normalised, CancellationToken token)
    {
        await EvaluateAsync(RedisScripts.LoginAttempts, LoginKey(normalised), "release", token);
    }

    private async Task<int> EvaluateAsync(string script, RedisKey key, RedisValue value, CancellationToken token)
    {
        RedisResult result = await redis.ScriptEvaluateAsync(script, [key], [value]).WaitAsync(token);
        return ((int)result + 999) / 1000;
    }

    private static RedisKey LoginKey(string normalised)
    {
        return $"accordry:limit:v1:attempts:{Digest(normalised)}";
    }

    private static string Digest(string value)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }
}
