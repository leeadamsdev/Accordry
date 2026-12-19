namespace Accordry.Persistence.Authentication;

public sealed record PendingPasswordReset(Guid AccountId, Guid DeliveryId, DateTimeOffset RequestedAt, DateTimeOffset ExpiresAt);
