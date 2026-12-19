using System.Text.Json;
using System.Text.Json.Serialization;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Accordry.Worker.Messaging;

internal sealed record DeliveryMessage(int Version, Guid DeliveryId)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 2
    };

    public static ValueTask PublishAsync(IChannel channel, Guid id, CancellationToken token)
    {
        var properties = new BasicProperties
        {
            Persistent = true,
            MessageId = id.ToString("D"),
            ContentType = "application/json"
        };
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new DeliveryMessage(1, id), Options);
        return channel.BasicPublishAsync(string.Empty, DeliveryQueues.Work, mandatory: true, properties, body, token);
    }

    public static Guid? Read(BasicDeliverEventArgs delivery)
    {
        if (delivery.Body.Length > 256 || delivery.BasicProperties.ContentType != "application/json")
        {
            return null;
        }

        try
        {
            DeliveryMessage? message = JsonSerializer.Deserialize<DeliveryMessage>(delivery.Body.Span, Options);
            return message is { Version: 1 } && message.DeliveryId != Guid.Empty
                && message.DeliveryId.ToString("D") == delivery.BasicProperties.MessageId
                ? message.DeliveryId
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
