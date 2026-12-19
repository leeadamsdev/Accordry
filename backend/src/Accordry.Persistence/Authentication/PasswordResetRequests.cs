using Accordry.Persistence.Messaging;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Accordry.Persistence.Authentication;

public sealed class PasswordResetRequests(AccordryDbContext db)
{
    // Include the recovery table even for unknown addresses. A missing migration must fail every lookup alike.
    private IQueryable<Account> Eligible => db.Users.Where(user => user.EmailConfirmed && user.DisabledAt == null
        && user.SecurityStamp != null && !db.Set<PendingPasswordReset>().Any(item => item.AccountId == user.Id
            && item.RequestedAt > DateTimeOffset.UtcNow.AddMinutes(-1)));

    public Task<Account?> FindEligibleAsync(string normalised, CancellationToken token)
    {
        return Eligible.AsNoTracking().SingleOrDefaultAsync(user => user.NormalizedEmail == normalised, token);
    }

    // Pass mail keys explicitly. The API's default data protection provider holds authentication keys.
    public async Task<bool> TryQueueAsync(Account account, Guid deliveryId, DateTimeOffset expiresAt, string resetToken,
        IDataProtectionProvider mailKeys, CancellationToken token)
    {
        if (account is not { EmailConfirmed: true, Email: { } recipient, SecurityStamp: not null, DisabledAt: null })
        {
            return false;
        }

        DbSet<PendingPasswordReset> pending = db.Set<PendingPasswordReset>();
        expiresAt = expiresAt.ToUniversalTime();
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        // Serialise replacements on the account. A concurrent winner changes the stamp even if Redis has restarted.
        string nextStamp = Guid.NewGuid().ToString("N");
        int changed = await Eligible.Where(user => user.Id == account.Id && user.ConcurrencyStamp == account.ConcurrencyStamp
                && user.Email == recipient && user.SecurityStamp == account.SecurityStamp && expiresAt > DateTimeOffset.UtcNow)
            .ExecuteUpdateAsync(update => update.SetProperty(user => user.ConcurrencyStamp, nextStamp), token);
        if (changed != 1)
        {
            return false;
        }

        // Use the same PostgreSQL transaction clock as the cooldown predicate across all replicas.
        DateTimeOffset requestedAt = await db.Users.Where(user => user.Id == account.Id)
            .Select(_ => DateTimeOffset.UtcNow).SingleAsync(token);
        await pending.Where(item => item.AccountId == account.Id).ExecuteDeleteAsync(token);
        pending.Add(new PendingPasswordReset(account.Id, deliveryId, requestedAt, expiresAt));
        AccountEmail.PasswordReset(recipient, resetToken).Enqueue(db, mailKeys, deliveryId, expiresAt);
        db.AddAuthenticationEvent("password_reset_request", "queued", account.Id);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return true;
    }
}
