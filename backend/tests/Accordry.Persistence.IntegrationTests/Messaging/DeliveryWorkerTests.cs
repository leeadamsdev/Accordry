using System.Text;
using System.Text.Json;
using Accordry.Api.IntegrationTests.Telemetry;
using Accordry.Migrator.Migrations;
using Accordry.Persistence.Messaging;
using Accordry.Worker.Messaging;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Xunit;

namespace Accordry.Persistence.IntegrationTests.Messaging;

public sealed class DeliveryWorkerTests
{
    private const string Work = "accordry.delivery.v1";
    private const string Dead = "accordry.dead.v1";

    [Fact]
    public async Task ReplicasRecoverFromBrokerOutageAndRedeliveryDoesNotRepeatTheReceipt()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        CancellationToken token = timeout.Token;
        await using RabbitMqFixture broker = await RabbitMqFixture.StartAsync(token);
        await using MailpitFixture inbox = await MailpitFixture.StartAsync(token);
        await AssertUnroutablePublishFailsAsync(broker, token);
        await using PostgresFixture postgres = await PostgresFixture.StartAsync(token);
        await using AccordryDbContext admin = postgres.CreateContext();
        await DatabaseMigration.ApplyAsync(admin, postgres.Keys, token);
        var outbox = new DeliveryOutbox(admin);
        string database = await postgres.GetWorkerConnectionStringAsync(token);
        DeliveryStatus original = await CheckSubmissionAndRecoveryAsync(postgres, broker, inbox, outbox, database, token);

        await using IConnection connection = await broker.ConnectAsync(token);
        await using IChannel channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true), token);
        await QueueRedeliveryAndPoisonAsync(channel, original.Id, token);
        var capture = new RejectingCollector("delivery.publish", "delivery.publications");
        await using WebApplication collector = capture.CreateServer();
        await collector.StartAsync(token);
        await using var replacement = new WorkerProcess(database, broker, inbox, Assert.Single(collector.Urls) + "/collector");
        await replacement.WaitUntilReadyAsync(token);
        await AssertQuarantinedAsync(channel, original.Id, token);
        Guid afterRestart = await EnqueueAsync(postgres, token);
        await WaitForReceiptAsync(outbox, afterRestart, token);
        AssertSafeSignal(await capture.Traces.Task.WaitAsync(token), broker.Password, afterRestart);
        AssertSafeSignal(await capture.Metrics.Task.WaitAsync(token), broker.Password, afterRestart);
        Assert.Equal(original, await outbox.FindAsync(original.Id, token));
        await inbox.AssertSingleMessageAsync(original.Id, token);
        Assert.Equal(0u, await channel.MessageCountAsync(Dead, token));
    }

    private static async Task<DeliveryStatus> CheckSubmissionAndRecoveryAsync(PostgresFixture postgres, RabbitMqFixture broker,
        MailpitFixture inbox, DeliveryOutbox outbox, string database, CancellationToken token)
    {
        var capture = new RejectingCollector("delivery.smtp", "delivery.smtp.attempts");
        await using WebApplication collector = capture.CreateServer();
        await collector.StartAsync(token);
        string endpoint = Assert.Single(collector.Urls) + "/collector";
        await using var first = new WorkerProcess(database, broker, inbox, endpoint);
        DeliveryStatus receipt;
        await using (var second = new WorkerProcess(database, broker, inbox, endpoint))
        {
            await Task.WhenAll(first.WaitUntilReadyAsync(token), second.WaitUntilReadyAsync(token));
            Guid id = await inbox.QueueVerificationAsync(postgres, token);
            receipt = await WaitForReceiptAsync(outbox, id, token, EmailState.Accepted);
            Assert.Equal(1, receipt.EmailAttempts);
            await inbox.AssertSingleMessageAsync(id, token);
            AssertSafeSignal(await capture.Traces.Task.WaitAsync(token), broker.Password, id);
            AssertSafeSignal(await capture.Metrics.Task.WaitAsync(token), broker.Password, id);
        }

        await broker.SetRunningAsync(false, token);
        Guid duringOutage = await EnqueueAsync(postgres, token);
        DeliveryStatus? queued = await outbox.FindAsync(duringOutage, token);
        Assert.NotNull(queued);
        Assert.Null(queued.ReceivedAt);
        await broker.SetRunningAsync(true, token);
        await WaitForReceiptAsync(outbox, duringOutage, token);
        return receipt;
    }

    private static void AssertSafeSignal(byte[] payload, string password, Guid id)
    {
        string text = Encoding.UTF8.GetString(payload);
        Assert.False(text.Contains(password, StringComparison.Ordinal));
        Assert.DoesNotContain(MailpitFixture.Recipient, text, StringComparison.Ordinal);
        Assert.DoesNotContain(MailpitFixture.VerificationToken, text, StringComparison.Ordinal);
        Assert.DoesNotContain(id.ToString("D"), text, StringComparison.Ordinal);
        Assert.Contains("Accordry.Worker", text, StringComparison.Ordinal);
    }

    private static async Task AssertUnroutablePublishFailsAsync(RabbitMqFixture broker, CancellationToken token)
    {
        // Before the first worker starts there is no queue. A broker ack alone would lose this publication.
        await using IConnection connection = await broker.ConnectAsync(token);
        await using IChannel channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true), token);
        await Assert.ThrowsAnyAsync<PublishException>(() => DeliveryMessage.PublishAsync(channel, Guid.NewGuid(), token).AsTask());
    }

    private static async Task<Guid> EnqueueAsync(PostgresFixture postgres, CancellationToken token)
    {
        await using var api = new AccordryDbContext(new DbContextOptionsBuilder<AccordryDbContext>()
            .UseNpgsql(postgres.ApiConnectionString).Options);
        var id = Guid.NewGuid();
        new DeliveryOutbox(api).Enqueue(id, DateTimeOffset.UtcNow.AddMinutes(5));
        await api.SaveChangesAsync(token);
        return id;
    }

    private static async Task<DeliveryStatus> WaitForReceiptAsync(DeliveryOutbox outbox, Guid id, CancellationToken token,
        EmailState? expected = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        while (true)
        {
            DeliveryStatus? status = await outbox.FindAsync(id, timeout.Token);
            Assert.NotNull(status);
            Assert.NotEqual(DeliveryState.Failed, status.State);
            Assert.NotEqual(DeliveryState.Expired, status.State);
            if (status.State == DeliveryState.Ready && status.EmailState is not (EmailState.Sending or EmailState.Queued))
            {
                Assert.Equal(expected, status.EmailState);
                Assert.NotNull(status.ReceivedAt);
                Assert.True(status.Attempts > 0);
                return status;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
        }
    }

    private static async Task QueueRedeliveryAndPoisonAsync(IChannel channel, Guid id, CancellationToken token)
    {
        var properties = new BasicProperties { MessageId = id.ToString("D"), ContentType = "application/json", Persistent = true };
        byte[] duplicate = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, deliveryId = id });
        await channel.BasicPublishAsync(string.Empty, Work, true, properties, duplicate, token);
        // Even a previous receipt may still be in flight when the process is terminated.
        BasicGetResult? delivery = await channel.BasicGetAsync(Work, autoAck: false, token);
        Assert.NotNull(delivery);
        await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: true, token);

        byte[] unsupported = JsonSerializer.SerializeToUtf8Bytes(new { version = 99, deliveryId = id });
        await channel.BasicPublishAsync(string.Empty, Work, true, properties, unsupported, token);
    }

    private static async Task AssertQuarantinedAsync(IChannel channel, Guid id, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (await channel.MessageCountAsync(Dead, timeout.Token) == 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
        }

        BasicGetResult? poison = await channel.BasicGetAsync(Dead, autoAck: true, token);
        Assert.NotNull(poison);
        using var payload = JsonDocument.Parse(poison.Body);
        Assert.Equal(99, payload.RootElement.GetProperty("version").GetInt32());
        Assert.Equal(id, payload.RootElement.GetProperty("deliveryId").GetGuid());
    }
}
