using Accordry.Persistence;
using Accordry.Persistence.Messaging;

namespace Accordry.Migrator.Messaging;

internal static class DeliveryCommands
{
    public static async Task<int> ExecuteAsync(AccordryDbContext context, string[] args, CancellationToken token)
    {
        var outbox = new DeliveryOutbox(context);
        switch (args)
        {
            case ["--delivery-failures"]:
                return await ListAsync(outbox, null, token);
            case ["--delivery-failures", var after] when Guid.TryParse(after, out Guid cursor):
                return await ListAsync(outbox, cursor, token);
            case ["--delivery-status", var value] when Guid.TryParse(value, out Guid id):
                DeliveryStatus? status = await outbox.FindAsync(id, token);
                if (status is null)
                {
                    Console.Error.WriteLine("Unknown delivery.");
                    return 1;
                }

                Console.WriteLine($"Delivery {id} {status.State}, attempts {status.Attempts}, expires {status.ExpiresAt:O}.");
                if (status.EmailState is { } email)
                {
                    Console.WriteLine($"Email {email}, attempts {status.EmailAttempts}.");
                }

                if (status.FailureId is { } failureId)
                {
                    Console.WriteLine($"Failure ID {failureId}");
                }

                return 0;
            case ["--replay-delivery", var delivery, var failure, var actor]
                when Guid.TryParse(delivery, out Guid deliveryId) && Guid.TryParse(failure, out Guid failedClaim)
                    && !string.IsNullOrWhiteSpace(actor) && actor.Length <= 128 && !actor.Any(char.IsControl):
                if (!await outbox.ReplayAsync(deliveryId, failedClaim, actor, token))
                {
                    Console.Error.WriteLine("No matching unexpired failure. Check the current delivery status.");
                    return 1;
                }

                Console.WriteLine($"Requeued delivery {deliveryId}.");
                return 0;
            default:
                Console.Error.WriteLine("Expected --delivery-failures [after-id], --delivery-status <id> or --replay-delivery <id> <failure-id> <actor>.");
                return 2;
        }
    }

    private static async Task<int> ListAsync(DeliveryOutbox outbox, Guid? after, CancellationToken token)
    {
        DeliveryStatus? cursor = after.HasValue ? await outbox.FindAsync(after.Value, token) : null;
        if (after.HasValue && cursor is null)
        {
            Console.Error.WriteLine("Unknown delivery cursor.");
            return 1;
        }

        foreach (Guid id in await outbox.FailedIdsAsync(token, cursor))
        {
            Console.WriteLine(id);
        }

        return 0;
    }
}
