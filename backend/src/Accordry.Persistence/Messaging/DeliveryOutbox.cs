using Accordry.Persistence.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Accordry.Persistence.Messaging;

public sealed class DeliveryOutbox(AccordryDbContext db)
{
    private const int MaximumAttempts = 8;

    private DbSet<OutboxEntry> Entries => db.Set<OutboxEntry>();

    private IQueryable<OutboxEntry> Replayable => Entries.Where(item => item.ExpiresAt > DateTimeOffset.UtcNow
        && (item.State == DeliveryState.Failed || item.EmailState == EmailState.Rejected
            || item.EmailState == EmailState.Exhausted || item.EmailState == EmailState.Unreadable)
        && (item.EmailState == null || db.Set<PendingVerification>().Any(active => active.DeliveryId == item.Id)));

    // The caller commits this row with its business change in the same SaveChanges transaction.
    public void Enqueue(Guid id, DateTimeOffset expiresAt)
    {
        Enqueue(id, expiresAt, null);
    }

    internal void Enqueue(Guid id, DateTimeOffset expiresAt, byte[]? protectedEmail)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(id, Guid.Empty);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Entries.Add(new OutboxEntry
        {
            Id = id,
            CreatedAt = now,
            ExpiresAt = expiresAt.ToUniversalTime(),
            AvailableAt = now,
            ProtectedEmail = protectedEmail,
            EmailState = protectedEmail is null ? null : EmailState.Queued,
            EmailDueAt = protectedEmail is null ? null : expiresAt.ToUniversalTime(),
            State = DeliveryState.Pending
        });
    }

    public Task<DateTimeOffset?> OldestPendingAsync(CancellationToken token)
    {
        return Entries.Where(item => item.ExpiresAt > DateTimeOffset.UtcNow &&
                (item.State == DeliveryState.Pending || item.State == DeliveryState.Publishing || item.State == DeliveryState.Published))
            .MinAsync(item => (DateTimeOffset?)item.CreatedAt, token);
    }

    public async Task<DeliveryClaim?> ClaimAsync(CancellationToken token)
    {
        // Bound contention and the cost of retiring old work per poll. No lock spans broker I/O.
        for (int scan = 0; scan < 8; scan++)
        {
            IQueryable<OutboxEntry> due = Entries.Where(item => item.AvailableAt <= DateTimeOffset.UtcNow);
            var candidate = await due.OrderBy(item => item.AvailableAt).ThenBy(item => item.Id)
                .Select(item => new { item.Id, item.ClaimId, item.Attempts, item.ExpiresAt }).FirstOrDefaultAsync(token);
            if (candidate is null)
            {
                return null;
            }

            IQueryable<OutboxEntry> current = due.Where(item => item.Id == candidate.Id && item.ClaimId == candidate.ClaimId);
            var claimId = Guid.NewGuid();
            int claimed = await current
                .Where(item => item.Attempts < MaximumAttempts && item.ExpiresAt > DateTimeOffset.UtcNow)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(item => item.State, DeliveryState.Publishing)
                    .SetProperty(item => item.ClaimId, claimId)
                    .SetProperty(item => item.Attempts, item => item.Attempts + 1)
                    .SetProperty(item => item.AvailableAt, item => DateTimeOffset.UtcNow.AddSeconds(30)), token);
            if (claimed == 1)
            {
                return new DeliveryClaim(candidate.Id, claimId, candidate.Attempts + 1, candidate.ExpiresAt);
            }

            await current.Where(item => item.Attempts >= MaximumAttempts || item.ExpiresAt <= DateTimeOffset.UtcNow)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(item => item.State, item =>
                        item.ExpiresAt <= DateTimeOffset.UtcNow ? DeliveryState.Expired : DeliveryState.Failed)
                    .SetProperty(item => item.AvailableAt, (DateTimeOffset?)null), token);
        }

        return null;
    }

    public async Task<bool> ConfirmAsync(DeliveryClaim claim, CancellationToken token)
    {
        // Broker confirmation is not consumer receipt. Recover lost messages using the same delivery ID.
        int changed = await Owned(claim).ExecuteUpdateAsync(update => update
            .SetProperty(item => item.State, DeliveryState.Published)
            .SetProperty(item => item.AvailableAt, item => DateTimeOffset.UtcNow.AddMinutes(2)), token);
        return changed == 1;
    }

    public async Task<bool> FailAsync(DeliveryClaim claim, CancellationToken token)
    {
        bool exhausted = claim.Attempt >= MaximumAttempts;
        double seconds = Math.Pow(2, claim.Attempt - 1) + Random.Shared.NextDouble();
        int changed = await Owned(claim).ExecuteUpdateAsync(update => update
            .SetProperty(item => item.State, exhausted ? DeliveryState.Failed : DeliveryState.Pending)
            .SetProperty(item => item.AvailableAt, item => exhausted ? null : DateTimeOffset.UtcNow.AddSeconds(seconds)), token);
        return changed == 1;
    }

    private IQueryable<OutboxEntry> Owned(DeliveryClaim claim)
    {
        return Entries.Where(item => item.Id == claim.Id && item.State == DeliveryState.Publishing
            && item.ClaimId == claim.ClaimId && item.Attempts == claim.Attempt
            && item.AvailableAt > DateTimeOffset.UtcNow && item.ExpiresAt > DateTimeOffset.UtcNow);
    }

    public async Task<ReceiptResult> AcceptAsync(Guid id, CancellationToken token)
    {
        // A delivery may beat its publisher's confirm, or arrive after the connection failed.
        int changed = await Entries.Where(item => item.Id == id && item.Attempts > 0
                && item.ReceivedAt == null && item.ExpiresAt > DateTimeOffset.UtcNow)
            .ExecuteUpdateAsync(update => update
                .SetProperty(item => item.ReceivedAt, item => DateTimeOffset.UtcNow)
                .SetProperty(item => item.State, DeliveryState.Ready)
                .SetProperty(item => item.EmailDueAt, item => item.EmailState == EmailState.Queued ? DateTimeOffset.UtcNow : null)
                .SetProperty(item => item.AvailableAt, (DateTimeOffset?)null), token);

        return changed == 1
            ? ReceiptResult.Ready
            : (await FindAsync(id, token))?.State switch
            {
                DeliveryState.Ready => ReceiptResult.Duplicate,
                DeliveryState.Expired => ReceiptResult.Expired,
                _ => ReceiptResult.Unknown
            };
    }

    public Task<DeliveryStatus?> FindAsync(Guid id, CancellationToken token)
    {
        IQueryable<OutboxEntry> failures = Replayable;
        return Entries.Where(item => item.Id == id)
            .Select(item => new DeliveryStatus(item.Id,
                item.ReceivedAt == null && item.ExpiresAt <= DateTimeOffset.UtcNow ? DeliveryState.Expired : item.State,
                item.Attempts, item.CreatedAt, item.ExpiresAt, item.ReceivedAt,
                failures.Any(failed => failed.Id == item.Id)
                    ? item.State == DeliveryState.Failed ? item.ClaimId : item.EmailClaimId
                    : null,
                item.EmailState, item.EmailAttempts))
            .SingleOrDefaultAsync(token);
    }

    public Task<List<Guid>> FailedIdsAsync(CancellationToken token, DeliveryStatus? after = null)
    {
        IQueryable<OutboxEntry> failures = Replayable.Concat(Entries.Where(item => item.EmailState == EmailState.Uncertain));
        if (after is not null)
        {
            failures = failures.Where(item => item.CreatedAt > after.CreatedAt ||
                (item.CreatedAt == after.CreatedAt && item.Id.CompareTo(after.Id) > 0));
        }

        return failures.OrderBy(item => item.CreatedAt).ThenBy(item => item.Id)
            .Select(item => item.Id).Take(50).ToListAsync(token);
    }

    public async Task<bool> ReplayAsync(Guid id, Guid failureId, string actor, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(actor.Length, 128);
        if (db.ChangeTracker.HasChanges())
        {
            throw new InvalidOperationException("Delivery replay requires a clean context.");
        }

        // Only the operator role can append the audit row. A stale command cannot replay a later failure.
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        IQueryable<OutboxEntry> failed = Replayable.Where(item => item.Id == id);
        int changed = await failed.Where(item => item.State == DeliveryState.Failed && item.ClaimId == failureId)
            .ExecuteUpdateAsync(update => update
                .SetProperty(item => item.State, DeliveryState.Pending)
                .SetProperty(item => item.Attempts, 0)
                .SetProperty(item => item.ClaimId, (Guid?)null)
                .SetProperty(item => item.AvailableAt, item => DateTimeOffset.UtcNow), token);
        if (changed == 0 && !await EmailOutbox.ReplayAsync(failed, failureId, token))
        {
            return false;
        }

        db.Add(new DeliveryReplay(failureId, id, DateTimeOffset.UtcNow, actor));
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return true;
    }
}
