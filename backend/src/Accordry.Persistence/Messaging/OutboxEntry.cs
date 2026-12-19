using Microsoft.EntityFrameworkCore;

namespace Accordry.Persistence.Messaging;

public enum DeliveryState
{
    Pending,
    Publishing,
    Published,
    Ready,
    Failed,
    Expired
}

public enum ReceiptResult
{
    Ready,
    Duplicate,
    Expired,
    Unknown
}

public enum EmailKind
{
    Verification,
    PasswordReset,
    PasswordChanged
}

public sealed record DeliveryClaim(Guid Id, Guid ClaimId, int Attempt, DateTimeOffset ExpiresAt);

public sealed record DeliveryStatus(Guid Id, DeliveryState State, int Attempts, DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt, DateTimeOffset? ReceivedAt, Guid? FailureId, EmailState? EmailState, int EmailAttempts);

internal sealed record DeliveryReplay(Guid Id, Guid DeliveryId, DateTimeOffset OccurredAt, string Actor);

internal sealed class OutboxEntry
{
    public required Guid Id { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public DeliveryState State { get; init; }
    public int Attempts { get; init; }
    public Guid? ClaimId { get; init; }
    public DateTimeOffset? ReceivedAt { get; init; }

    // Next publish, lease deadline or receipt deadline. Null removes terminal work from the due range.
    public DateTimeOffset? AvailableAt { get; init; }

    // Broker redelivery never resets the separate SMTP attempt budget.
    public byte[]? ProtectedEmail { get; init; }
    public EmailKind? EmailKind { get; init; }
    public EmailState? EmailState { get; init; }
    public int EmailAttempts { get; init; }
    public Guid? EmailClaimId { get; init; }
    public DateTimeOffset? EmailDueAt { get; init; }

    internal static void Configure(ModelBuilder builder)
    {
        builder.Entity<OutboxEntry>(entry =>
        {
            entry.ToTable("delivery_outbox");
            entry.Property(item => item.Id).ValueGeneratedNever();
            entry.Property(item => item.State).HasConversion<string>().HasMaxLength(16);
            entry.Property(item => item.EmailState).HasConversion<string>().HasMaxLength(16);
            entry.Property(item => item.EmailKind).HasConversion<string>().HasMaxLength(24);
            entry.Property(item => item.EmailAttempts).HasDefaultValue(0).ValueGeneratedNever();
            entry.HasIndex(item => new { item.EmailDueAt, item.Id });
            entry.HasIndex(item => new { item.AvailableAt, item.Id });
            entry.HasIndex(item => new { item.State, item.CreatedAt });
        });
        builder.Entity<DeliveryReplay>(entry =>
        {
            entry.ToTable("delivery_replays");
            entry.Property(item => item.Id).ValueGeneratedNever();
            entry.Property(item => item.Actor).HasMaxLength(128);
        });
    }
}
