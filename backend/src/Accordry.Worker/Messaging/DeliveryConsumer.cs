using System.Diagnostics;
using Accordry.Persistence;
using Accordry.Persistence.Messaging;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Accordry.Worker.Messaging;

internal sealed class DeliveryConsumer(IDbContextFactory<AccordryDbContext> contexts, RabbitSettings settings)
{
    public async Task StartAsync(IChannel channel, CancellationTokenSource session, CancellationToken token)
    {
        await channel.BasicQosAsync(0, 1, global: false, token);
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, delivery) => HandleAsync(channel, delivery, session.Token);
        consumer.UnregisteredAsync += (_, _) => session.CancelAsync();
        await channel.BasicConsumeAsync(DeliveryQueues.Work, autoAck: false, consumer, token);
    }

    private async Task HandleAsync(IChannel channel, BasicDeliverEventArgs delivery, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, delivery.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        using Activity? activity = WorkerTelemetry.Source.StartActivity("delivery.receive", ActivityKind.Consumer);
        Guid? id = DeliveryMessage.Read(delivery);
        ReceiptResult result = id.HasValue ? await ReceiveAsync(id.Value, deadline.Token) : ReceiptResult.Unknown;
        WorkerTelemetry.Receipts.Add(1, new KeyValuePair<string, object?>("outcome", result.ToString()));

        if (result == ReceiptResult.Unknown)
        {
            await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, deadline.Token);
            return;
        }

        // The durable Ready transition survives a lost ack. Redelivery cannot start the job twice.
        await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, deadline.Token);
    }

    private async Task<ReceiptResult> ReceiveAsync(Guid id, CancellationToken token)
    {
        await using AccordryDbContext db = await contexts.CreateDbContextAsync(token);
        return await new DeliveryOutbox(db).AcceptAsync(id, token);
    }
}
