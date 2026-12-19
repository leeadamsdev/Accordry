using Accordry.Persistence.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Accordry.Persistence.Messaging;

public sealed class EmailClaim(Guid id, Guid claimId, int attempt, DateTimeOffset expiresAt, byte[] encrypted)
{
    public Guid Id { get; } = id;
    public Guid ClaimId { get; } = claimId;
    public int Attempt { get; } = attempt;
    public DateTimeOffset ExpiresAt { get; } = expiresAt;

    public VerificationEmail Open(IDataProtectionProvider keys)
    {
        return VerificationEmail.Open(keys, Id, encrypted);
    }
}

public sealed class EmailOutbox(AccordryDbContext db, Action? onInterruptedSubmission = null)
{
    private const int MaximumAttempts = 5;
    private DbSet<OutboxEntry> Entries => db.Set<OutboxEntry>();

    public async Task<EmailClaim?> ClaimAsync(CancellationToken token)
    {
        // Before receipt the only deadline is payload expiry. Receipt makes the email due immediately.
        for (int scan = 0; scan < 8; scan++)
        {
            IQueryable<OutboxEntry> due = Entries.Where(item => item.EmailDueAt <= DateTimeOffset.UtcNow);
            var next = await due.OrderBy(item => item.EmailDueAt).ThenBy(item => item.Id)
                .Select(item => new { item.Id, item.EmailState, item.EmailClaimId, item.EmailAttempts, item.ExpiresAt, item.ProtectedEmail })
                .FirstOrDefaultAsync(token);
            if (next is null)
            {
                return null;
            }

            IQueryable<OutboxEntry> current = due.Where(item => item.Id == next.Id
                && item.EmailState == next.EmailState && item.EmailClaimId == next.EmailClaimId);
            DbSet<PendingVerification> pending = db.Set<PendingVerification>();
            var claimId = Guid.NewGuid();
            int changed = await current.Where(item => item.EmailState == EmailState.Queued &&
                    item.ReceivedAt != null && item.ExpiresAt > DateTimeOffset.UtcNow &&
                    pending.Any(verification => verification.DeliveryId == item.Id))
                .ExecuteUpdateAsync(update => update
                    .SetProperty(item => item.EmailState, EmailState.Sending)
                    .SetProperty(item => item.EmailClaimId, claimId)
                    .SetProperty(item => item.EmailAttempts, item => item.EmailAttempts + 1)
                    .SetProperty(item => item.EmailDueAt, item => DateTimeOffset.UtcNow.AddSeconds(60)), token);
            if (changed == 1)
            {
                return new EmailClaim(next.Id, claimId, next.EmailAttempts + 1, next.ExpiresAt,
                    next.ProtectedEmail ?? throw new InvalidOperationException("Missing verification email."));
            }

            if (await RetireAsync(current, pending, token) == 1 && next.EmailState == EmailState.Sending)
            {
                onInterruptedSubmission?.Invoke();
            }
        }

        return null;
    }

    private static Task<int> RetireAsync(IQueryable<OutboxEntry> current, DbSet<PendingVerification> pending,
        CancellationToken token)
    {
        // A crashed sender may have reached the relay. Never let a replacement submit again.
        return current.Where(item => item.EmailState == EmailState.Sending || item.ExpiresAt <= DateTimeOffset.UtcNow ||
                !pending.Any(verification => verification.DeliveryId == item.Id))
            .ExecuteUpdateAsync(update => update
                .SetProperty(item => item.EmailState, item => item.EmailState == EmailState.Sending
                    ? EmailState.Uncertain : item.ExpiresAt <= DateTimeOffset.UtcNow ? EmailState.Expired : EmailState.Superseded)
                .SetProperty(item => item.ProtectedEmail, (byte[]?)null)
                .SetProperty(item => item.EmailDueAt, (DateTimeOffset?)null), token);
    }

    public async Task<bool> CompleteAsync(EmailClaim claim, EmailOutcome outcome, CancellationToken token)
    {
        EmailState state = outcome switch
        {
            EmailOutcome.Accepted => EmailState.Accepted,
            EmailOutcome.TemporaryFailure => claim.Attempt < MaximumAttempts ? EmailState.Queued : EmailState.Exhausted,
            EmailOutcome.Rejected => EmailState.Rejected,
            EmailOutcome.Uncertain => EmailState.Uncertain,
            EmailOutcome.Expired => EmailState.Expired,
            EmailOutcome.Unreadable => EmailState.Unreadable,
            _ => throw new ArgumentOutOfRangeException(nameof(outcome))
        };
        bool retain = state is EmailState.Queued or EmailState.Exhausted or EmailState.Rejected or EmailState.Unreadable;
        double seconds = 5 * Math.Pow(2, claim.Attempt - 1) + Random.Shared.NextDouble();
        int changed = await Entries.Where(item => item.Id == claim.Id && item.EmailState == EmailState.Sending &&
                item.EmailClaimId == claim.ClaimId)
            .ExecuteUpdateAsync(update => update
                .SetProperty(item => item.EmailState, state)
                .SetProperty(item => item.ProtectedEmail, item => retain ? item.ProtectedEmail : null)
                .SetProperty(item => item.EmailDueAt, item => !retain ? null :
                    state == EmailState.Queued && DateTimeOffset.UtcNow.AddSeconds(seconds) < item.ExpiresAt
                        ? DateTimeOffset.UtcNow.AddSeconds(seconds) : item.ExpiresAt), token);
        return changed == 1;
    }

    internal static async Task<bool> ReplayAsync(IQueryable<OutboxEntry> failed, Guid failureId, CancellationToken token)
    {
        int changed = await failed.Where(item => item.State == DeliveryState.Ready && item.EmailClaimId == failureId)
            .ExecuteUpdateAsync(update => update
                .SetProperty(item => item.EmailState, EmailState.Queued)
                .SetProperty(item => item.EmailDueAt, item => DateTimeOffset.UtcNow)
                .SetProperty(item => item.EmailAttempts, 0)
                .SetProperty(item => item.EmailClaimId, (Guid?)null), token);
        return changed == 1;
    }
}
