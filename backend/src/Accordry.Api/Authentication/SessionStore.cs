using System.Security.Cryptography;
using System.Text;
using StackExchange.Redis;

namespace Accordry.Api.Authentication;

internal sealed record SessionInfo(string Id, bool Current, DateTime CreatedAt, DateTime LastSeenAt, DateTime ExpiresAt);

// The browser must present a protected cookie. The public session ID alone never authenticates a request.
internal sealed record Session(Guid AccountId, string Stamp, string Id)
{
    public RedisKey Key => KeyFor(AccountId, Stamp);

    public static RedisKey KeyFor(Guid accountId, string stamp)
    {
        return $"accordry:session:v1:{accountId:N}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp)))}";
    }
}

internal sealed class SessionStore(IDatabase redis, AuthSettings settings)
{
    public async Task CreateAsync(Session session, CancellationToken token)
    {
        await EvaluateAsync("create", session, token);
    }

    public async Task<bool> TouchAsync(Session session, CancellationToken token)
    {
        return (int)await EvaluateAsync("touch", session, token) == 1;
    }

    public async Task<SessionInfo[]> ListAsync(Session session, CancellationToken token)
    {
        RedisResult result = await EvaluateAsync("list", session, token);
        RedisResult[] rows = (RedisResult[]?)result ?? throw new InvalidDataException();
        return [.. rows.Select(row => ReadInfo(row, session.Id))
            .OrderByDescending(item => item.CreatedAt).ThenBy(item => item.Id, StringComparer.Ordinal)];
    }

    public async Task<bool> RevokeAsync(Session session, string id, CancellationToken token)
    {
        return await redis.HashDeleteAsync(session.Key, id).WaitAsync(token);
    }

    public async Task RevokeAllAsync(Guid accountId, string stamp, CancellationToken token)
    {
        await redis.KeyDeleteAsync(Session.KeyFor(accountId, stamp)).WaitAsync(token);
    }

    private Task<RedisResult> EvaluateAsync(string operation, Session session, CancellationToken token)
    {
        RedisValue[] values = [operation, session.Id, settings.IdleSeconds * 1000, settings.LifetimeSeconds * 1000];
        return redis.ScriptEvaluateAsync(RedisScripts.Sessions, [session.Key], values).WaitAsync(token);
    }

    private static SessionInfo ReadInfo(RedisResult row, string currentId)
    {
        RedisResult[] fields = (RedisResult[]?)row ?? throw new InvalidDataException();
        string id = fields[0].ToString();
        return new SessionInfo(id, id == currentId, Timestamp(fields[1]), Timestamp(fields[2]), Timestamp(fields[3]));
    }

    private static DateTime Timestamp(RedisResult value)
    {
        return DateTimeOffset.FromUnixTimeMilliseconds((long)value).UtcDateTime;
    }
}
