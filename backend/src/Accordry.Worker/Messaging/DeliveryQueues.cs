using RabbitMQ.Client;

namespace Accordry.Worker.Messaging;

internal static class DeliveryQueues
{
    public const string Work = "accordry.delivery.v1";
    public const string Dead = "accordry.dead.v1";

    public static async Task DeclareAsync(IChannel channel, CancellationToken token)
    {
        await channel.QueueDeclareAsync(Dead, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" }, cancellationToken: token);
        await channel.QueueDeclareAsync(Work, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-queue-type"] = "quorum",
                ["x-overflow"] = "reject-publish",
                ["x-delivery-limit"] = 8,
                ["x-dead-letter-exchange"] = string.Empty,
                ["x-dead-letter-routing-key"] = Dead,
                ["x-dead-letter-strategy"] = "at-least-once"
            }, cancellationToken: token);
    }
}
