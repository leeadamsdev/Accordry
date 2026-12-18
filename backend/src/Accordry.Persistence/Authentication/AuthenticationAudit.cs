using Microsoft.EntityFrameworkCore;

namespace Accordry.Persistence.Authentication;

public sealed class AuthenticationAudit(DbContextOptions<AccordryDbContext> options)
{
    // An independent audit write must never flush tracked changes from a failed Identity operation.
    public async Task RecordAsync(string action, string outcome, Guid? accountId, CancellationToken token)
    {
        await using var db = new AccordryDbContext(options);
        db.AddAuthenticationEvent(action, outcome, accountId);
        await db.SaveChangesAsync(token);
    }
}

internal sealed record AuthenticationEvent(Guid Id, DateTimeOffset OccurredAt, string Action, string Outcome, Guid? AccountId);
