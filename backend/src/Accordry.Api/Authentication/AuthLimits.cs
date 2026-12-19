using System.Net;
using System.Security.Cryptography;
using System.Text;
using StackExchange.Redis;

namespace Accordry.Api.Authentication;

internal enum AuthOperation
{
    Register,
    Login,
    Verify,
    Resend,
    ForgotPassword,
    ResetPassword
}

internal sealed class AuthLimits(IDatabase redis)
{
    public Task<int> CheckAddressAsync(IPAddress address, AuthOperation operation, CancellationToken token)
    {
        int limit = operation is AuthOperation.Register or AuthOperation.Resend or AuthOperation.ForgotPassword ? 10 : 30;
        RedisKey key = $"accordry:limit:v1:{operation.ToString().ToLowerInvariant()}:{Digest(address.MapToIPv6().ToString())}";
        return EvaluateAsync(RedisScripts.RateLimit, key, limit, token);
    }

    public Task<int> CheckEmailAsync(string normalised, AuthOperation operation, CancellationToken token)
    {
        return operation switch
        {
            AuthOperation.Register => EvaluateAsync(RedisScripts.RateLimit, $"accordry:limit:v1:signup:{Digest(normalised)}", 5, token),
            AuthOperation.Resend => EvaluateAsync(RedisScripts.RateLimit, $"accordry:limit:v1:resend-email:{Digest(normalised)}", 1, token),
            AuthOperation.ForgotPassword => EvaluateAsync(RedisScripts.RateLimit,
                $"accordry:limit:v1:forgot-email:{Digest(normalised)}", 1, token),
            AuthOperation.Login => EvaluateAsync(RedisScripts.LoginAttempts, LoginKey(normalised), "reserve", token),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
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
