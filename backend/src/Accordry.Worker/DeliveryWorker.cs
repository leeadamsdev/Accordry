using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Accordry.Worker.Messaging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Accordry.Worker;

internal sealed partial class DeliveryWorker(ConnectionFactory factory, RabbitSettings settings, DeliveryPublisher publisher,
    DeliveryConsumer consumer, ILogger<DeliveryWorker> logger, IHostApplicationLifetime host) : BackgroundService
{
    private enum Role
    {
        Publisher,
        Consumer
    }

    private int _connected;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Resource alarms can block every channel on a publishing connection, including acknowledgements.
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        Task publish = SuperviseAsync(Role.Publisher, lifetime.Token);
        Task receive = SuperviseAsync(Role.Consumer, lifetime.Token);
        await Task.WhenAny(publish, receive);
        await lifetime.CancelAsync();
        try
        {
            await Task.WhenAll(publish, receive);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Environment.ExitCode = 1;
            Fatal(logger, Describe(error), error.StackTrace);
            host.StopApplication();
        }
    }

    private async Task SuperviseAsync(Role role, CancellationToken stoppingToken)
    {
        int delay = 1;
        while (!stoppingToken.IsCancellationRequested)
        {
            long started = Stopwatch.GetTimestamp();
            try
            {
                await RunSessionAsync(role, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error) when (CanReconnect(error))
            {
                if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromMinutes(1))
                {
                    delay = 1;
                }

                WorkerTelemetry.Reconnects.Add(1);
                Retrying(logger, role, Describe(error), delay);
                await Task.Delay(TimeSpan.FromSeconds(delay + Random.Shared.NextDouble()), stoppingToken);
                delay = Math.Min(30, delay * 2);
            }
        }
    }

    private static bool CanReconnect(Exception error)
    {
        return error switch
        {
            BrokerUnreachableException broker when broker.GetBaseException() is AuthenticationFailureException => false,
            OperationInterruptedException { ShutdownReason.ReplyCode: 403 or 406 } => false,
            IOException or OperationInterruptedException or TimeoutException or OperationCanceledException => true,
            NpgsqlException database => database.IsTransient,
            InvalidOperationException { InnerException: NpgsqlException database } => database.IsTransient,
            _ => false
        };
    }

    private static string Describe(Exception error)
    {
        return error switch
        {
            PostgresException postgres => $"SQLSTATE {postgres.SqlState}",
            OperationInterruptedException { ShutdownReason: { } reason } => $"AMQP {reason.ReplyCode}",
            _ => error.GetBaseException().GetType().Name
        };
    }

    private async Task RunSessionAsync(Role role, CancellationToken stoppingToken)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        startup.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds * 2));
        await using IConnection connection = await factory.CreateConnectionAsync($"Accordry.Worker.{role}", startup.Token);
        bool publishing = role == Role.Publisher;
        var options = new CreateChannelOptions(publisherConfirmationsEnabled: publishing,
            publisherConfirmationTrackingEnabled: publishing);
        await using IChannel channel = await connection.CreateChannelAsync(options, startup.Token);
        channel.ChannelShutdownAsync += (_, _) => session.CancelAsync();
        await DeliveryQueues.DeclareAsync(channel, startup.Token);
        var failure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (publishing)
        {
            await publisher.MeasureAsync(channel, startup.Token);
        }
        else
        {
            channel.CallbackExceptionAsync += (_, error) =>
            {
                failure.TrySetResult(error.Exception);
                return Task.CompletedTask;
            };
            await consumer.StartAsync(channel, session, startup.Token);
        }

        try
        {
            if (Interlocked.Increment(ref _connected) == 2)
            {
                Ready(logger);
            }

            if (publishing)
            {
                await publisher.RunAsync(channel, session.Token);
            }
            else
            {
                // Closing the channel after a handler failure requeues the unacknowledged delivery.
                ExceptionDispatchInfo.Throw(await failure.Task.WaitAsync(session.Token));
            }
            session.Token.ThrowIfCancellationRequested();
        }
        finally
        {
            Interlocked.Decrement(ref _connected);
        }
    }

    [LoggerMessage(EventId = 2000, Level = LogLevel.Information, Message = "Delivery worker ready")]
    private static partial void Ready(ILogger logger);

    [LoggerMessage(EventId = 2001, Level = LogLevel.Warning,
        Message = "Delivery {Role} interrupted ({Reason}). Reconnecting after {DelaySeconds}s plus jitter.")]
    private static partial void Retrying(ILogger logger, Role role, string reason, int delaySeconds);

    [LoggerMessage(EventId = 2002, Level = LogLevel.Critical, Message = "Delivery worker stopped ({Reason}) {Stack}")]
    private static partial void Fatal(ILogger logger, string reason, string? stack);
}
