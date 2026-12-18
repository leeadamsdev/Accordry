using Microsoft.AspNetCore.Identity;

namespace Accordry.Persistence.Authentication;

public sealed class Account : IdentityUser<Guid>
{
    public DateTimeOffset? DisabledAt { get; set; }
}
