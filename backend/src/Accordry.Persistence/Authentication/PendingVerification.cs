namespace Accordry.Persistence.Authentication;

public sealed record PendingVerification(Guid AccountId, Guid DeliveryId, DateTimeOffset RequestedAt, DateTimeOffset ExpiresAt);
