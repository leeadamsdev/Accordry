using System.Diagnostics;
using Accordry.Persistence;
using Accordry.Persistence.Messaging;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Accordry.Worker.Messaging;

internal sealed class DeliveryPublisher(IDbContextFactory<AccordryDbContext> contexts, RabbitSettings settings)
{
    public async Task RunAsync(IChannel channel, CancellationToken token)
    {
        long measuredAt = Stopwatch.GetTimestamp();
        while (!token.IsCancellationRequested)
        {
            bool claimed = await TryPublishAsync(channel, token);
            if (Stopwatch.GetElapsedTime(measuredAt) >= TimeSpan.FromSeconds(30))
            {
                await MeasureAsync(channel, token);
                measuredAt = Stopwatch.GetTimestamp();
            }

            if (!claimed)
            {
                await Task.Delay(settings.PollMilliseconds, token);
            }
        }
    }

    public async Task MeasureAsync(IChannel channel, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        await using AccordryDbContext db = await contexts.CreateDbContextAsync(deadline.Token);
        DateTimeOffset? oldest = await new DeliveryOutbox(db).OldestPendingAsync(deadline.Token);
        WorkerTelemetry.Oldest.Record(oldest.HasValue ? Math.Max(0, (DateTimeOffset.UtcNow - oldest.Value).TotalSeconds) : 0);
        WorkerTelemetry.Depth.Record(await channel.MessageCountAsync(DeliveryQueues.Work, deadline.Token));
        WorkerTelemetry.DeadLetters.Record(await channel.MessageCountAsync(DeliveryQueues.Dead, deadline.Token));
    }

    private async Task<bool> TryPublishAsync(IChannel channel, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds * 2));
        await using AccordryDbContext db = await contexts.CreateDbContextAsync(deadline.Token);
        var outbox = new DeliveryOutbox(db);
        DeliveryClaim? claim = await outbox.ClaimAsync(deadline.Token);
        if (claim is null)
        {
            return false;
        }

        using Activity? activity = WorkerTelemetry.Source.StartActivity("delivery.publish", ActivityKind.Producer);
        using var publish = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        publish.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        try
        {
            await DeliveryMessage.PublishAsync(channel, claim.Id, publish.Token);
        }
        catch (PublishException)
        {
            // A negative confirm or mandatory return is a known failure. For an uncertain
            // connection loss the persisted claim remains recoverable on lease expiry.
            await outbox.FailAsync(claim, deadline.Token);
            activity?.SetStatus(ActivityStatusCode.Error);
            WorkerTelemetry.Publications.Add(1, new KeyValuePair<string, object?>("outcome", "rejected"));
            return true;
        }

        await outbox.ConfirmAsync(claim, deadline.Token);
        WorkerTelemetry.Publications.Add(1, new KeyValuePair<string, object?>("outcome", "confirmed"));
        return true;
    }
}
