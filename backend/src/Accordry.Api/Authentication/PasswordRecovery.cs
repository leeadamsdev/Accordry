using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using Accordry.Persistence;
using Accordry.Persistence.Authentication;
using Accordry.Persistence.Messaging;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Validation;
using StackExchange.Redis;

namespace Accordry.Api.Authentication;

[ValidatableType]
internal sealed class ForgotPasswordRequest
{
    [Required, EmailAddress, MaxLength(256)]
    public required string Email
    {
        get;
        init => field = value?.Trim() ?? string.Empty;
    }
}

[ValidatableType]
internal sealed class ResetPasswordRequest
{
    [Required, MaxLength(4096)]
    public required string Token { get; init; }

    [Required(AllowEmptyStrings = true), MaxLength(AccountCredentials.MaximumPasswordLength * 2)]
    public required string Password { get; init; }
}

internal sealed partial class PasswordRecovery(AccordryDbContext db, AuthSettings settings, UserManager<Account> manager,
    IDataProtectionProvider protection, AccountMailKeys mail, PasswordResetRequests requests, SessionStore sessions,
    ILogger<PasswordRecovery> logger)
{
    private readonly AccountLinks _links = AccountLinks.PasswordReset(protection);

    public async Task RequestAsync(string normalised, CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        Account? account = await requests.FindEligibleAsync(normalised, token);
        if (account is { Email: { } recipient, SecurityStamp: { } stamp })
        {
            DateTimeOffset expires = DateTimeOffset.UtcNow.AddSeconds(settings.PasswordResetLifetimeSeconds);
            var id = Guid.CreateVersion7();
            string link = _links.Issue(new AccountLink(account.Id, id, recipient, stamp), expires);
            await requests.TryQueueAsync(account, id, expires, link, mail.Keys, token);
        }

        // Cover normal lookup and commit latency on every accepted path without holding a transaction open.
        TimeSpan remaining = TimeSpan.FromMilliseconds(250) - Stopwatch.GetElapsedTime(started);
        if (remaining > TimeSpan.Zero)
        {
            await Task.Delay(remaining, token);
        }
    }

    public async Task<bool> ResetAsync(ResetPasswordRequest request, CancellationToken token)
    {
        AccountLink? ticket = _links.Read(request.Token);
        if (ticket is null || !await ReplacePasswordAsync(ticket, request.Password, token))
        {
            return false;
        }

        // The committed stamp change already rejects old cookies. Delete only the old Redis hash.
        try
        {
            await sessions.RevokeAllAsync(ticket.AccountId, ticket.SecurityStamp, token);
        }
        catch (Exception error) when (error is RedisException or TimeoutException ||
            (error is OperationCanceledException && token.IsCancellationRequested))
        {
            CleanupDeferred(logger, error.GetType().Name);
        }

        return true;
    }

    private async Task<bool> ReplacePasswordAsync(AccountLink ticket, string password, CancellationToken token)
    {
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        // Lock in the same order as request replacement. A concurrent reset rotates the security stamp.
        string nextStamp = Guid.NewGuid().ToString("N");
        int changed = await db.Users.Where(user => user.Id == ticket.AccountId && user.EmailConfirmed
                && user.DisabledAt == null && user.Email == ticket.Email && user.SecurityStamp == ticket.SecurityStamp)
            .ExecuteUpdateAsync(update => update.SetProperty(user => user.ConcurrencyStamp, nextStamp), token);
        if (changed != 1 || await db.Set<PendingPasswordReset>().Where(item => item.AccountId == ticket.AccountId
                && item.DeliveryId == ticket.DeliveryId && item.ExpiresAt > DateTimeOffset.UtcNow)
            .ExecuteDeleteAsync(token) != 1)
        {
            return false;
        }

        Account account = await db.Users.SingleAsync(user => user.Id == ticket.AccountId, token);
        // Only clear the tracked value. Identity validates, hashes and rotates the stamp in the same save.
        account.PasswordHash = null;
        db.AddAuthenticationEvent("password_reset", "completed", account.Id);
        AccountEmail.PasswordChanged(ticket.Email).Enqueue(db, mail.Keys, Guid.CreateVersion7(), DateTimeOffset.UtcNow.AddDays(1));
        IdentityResult result = await manager.AddPasswordAsync(account, password);
        if (!result.Succeeded || account.SecurityStamp is null || account.SecurityStamp == ticket.SecurityStamp)
        {
            throw new InvalidOperationException("Unable to replace credentials and revoke sessions.");
        }

        await transaction.CommitAsync(token);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Old sessions remain in Redis until expiry after a password reset ({ErrorType}).")]
    private static partial void CleanupDeferred(ILogger logger, string errorType);
}
