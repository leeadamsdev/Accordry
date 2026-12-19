using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text.Json;
using Accordry.Persistence;
using Accordry.Persistence.Authentication;
using Accordry.Persistence.Messaging;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Validation;

namespace Accordry.Api.Authentication;

[ValidatableType]
internal sealed class VerifyEmailRequest
{
    [Required, MaxLength(4096)]
    public required string Token { get; init; }

    [Required(AllowEmptyStrings = true), MaxLength(AccountCredentials.MaximumPasswordLength * 2)]
    public required string Password { get; init; }
}

[ValidatableType]
internal sealed class RegistrationEmail
{
    [Required, EmailAddress, MaxLength(256)]
    public required string Email
    {
        get;
        init => field = value?.Trim() ?? string.Empty;
    }
}

internal sealed class EmailVerification(AccordryDbContext db, AuthSettings settings, UserManager<Account> manager,
    IDataProtectionProvider protection, VerificationMailKeys mail)
{
    private readonly ITimeLimitedDataProtector _links = protection.CreateProtector("Accordry.VerifyEmail.v1")
        .ToTimeLimitedDataProtector();

    private DbSet<PendingVerification> Pending => db.Set<PendingVerification>();

    public void Queue(Account account)
    {
        string recipient = account.Email ?? throw new InvalidOperationException("Missing account email.");
        string stamp = account.SecurityStamp ?? throw new InvalidOperationException("Missing account security stamp.");
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset expires = now.AddSeconds(settings.VerificationLifetimeSeconds);
        var id = Guid.CreateVersion7();
        var ticket = new Ticket(account.Id, id, recipient, stamp);
        var email = new VerificationEmail
        {
            Recipient = recipient,
            Token = _links.Protect(JsonSerializer.Serialize(ticket), expires)
        };
        Pending.Add(new PendingVerification(account.Id, id, now, expires));
        email.Enqueue(db, mail.Keys, id, expires);
    }

    public async Task ResendAsync(string normalised, CancellationToken token)
    {
        Account? account = await db.Users.AsNoTracking().SingleOrDefaultAsync(user =>
            user.NormalizedEmail == normalised && !user.EmailConfirmed && user.DisabledAt == null, token);
        if (account?.SecurityStamp is null)
        {
            return;
        }

        // Both resend and redemption lock the account first. A stale resend cannot replace a newer link.
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        string nextStamp = Guid.NewGuid().ToString("N");
        int changed = await db.Users.Where(user => user.Id == account.Id && user.ConcurrencyStamp == account.ConcurrencyStamp
                && user.Email == account.Email && user.SecurityStamp == account.SecurityStamp && !user.EmailConfirmed
                && user.DisabledAt == null && !Pending.Any(item => item.AccountId == user.Id &&
                    item.RequestedAt > DateTimeOffset.UtcNow.AddMinutes(-1)))
            .ExecuteUpdateAsync(update => update.SetProperty(user => user.ConcurrencyStamp, nextStamp), token);
        if (changed == 0)
        {
            return;
        }

        await Pending.Where(item => item.AccountId == account.Id).ExecuteDeleteAsync(token);
        Queue(account);
        db.AddAuthenticationEvent("resend_verification", "queued", account.Id);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
    }

    public async Task<bool> ConfirmAsync(VerifyEmailRequest request, CancellationToken token)
    {
        Ticket? ticket = Read(request.Token);
        if (ticket is null)
        {
            return false;
        }

        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        string nextStamp = Guid.NewGuid().ToString("N");
        // Never activate a password set by someone else on a legacy unconfirmed account.
        int changed = await db.Users.Where(user => user.Id == ticket.AccountId && !user.EmailConfirmed
                && user.DisabledAt == null && user.Email == ticket.Email && user.SecurityStamp == ticket.SecurityStamp)
            .ExecuteUpdateAsync(update => update
                .SetProperty(user => user.EmailConfirmed, true)
                .SetProperty(user => user.PasswordHash, (string?)null)
                .SetProperty(user => user.ConcurrencyStamp, nextStamp), token);

        // Check the current delivery after obtaining the account lock. Roll back both writes on a stale token.
        if (changed != 1 || await Pending.Where(item => item.AccountId == ticket.AccountId
                && item.DeliveryId == ticket.DeliveryId && item.ExpiresAt > DateTimeOffset.UtcNow)
            .ExecuteDeleteAsync(token) != 1)
        {
            return false;
        }

        Account account = await db.Users.SingleAsync(user => user.Id == ticket.AccountId, token);
        db.AddAuthenticationEvent("verify_email", "confirmed", account.Id);
        IdentityResult result = await manager.AddPasswordAsync(account, request.Password);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException("Unable to set the verified account password.");
        }

        await transaction.CommitAsync(token);
        return true;
    }

    private Ticket? Read(string value)
    {
        try
        {
            return JsonSerializer.Deserialize<Ticket>(_links.Unprotect(value));
        }
        catch (Exception error) when (error is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }

    private sealed record Ticket(Guid AccountId, Guid DeliveryId, string Email, string SecurityStamp);
}
