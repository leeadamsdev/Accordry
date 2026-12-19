using System.Security.Cryptography;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using RabbitMQ.Client;

namespace Accordry.Persistence.IntegrationTests.Messaging;

internal sealed class RabbitMqFixture(IContainer container, string password) : IAsyncDisposable
{
    public int Port => container.GetMappedPublicPort(5672);
    public string Password { get; } = password;

    public static async Task<RabbitMqFixture> StartAsync(CancellationToken token)
    {
        string dockerfile = Path.Combine(AppContext.BaseDirectory, "rabbitmq.Dockerfile");
        string firstLine = (await File.ReadAllLinesAsync(dockerfile, token))[0];
        if (!firstLine.StartsWith("FROM rabbitmq:", StringComparison.Ordinal) ||
            !firstLine.Contains("@sha256:", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Expected a digest-pinned RabbitMQ base image.");
        }

        // Compose checks restricted broker grants. This isolated node also allows the test to inspect dead letters.
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        IContainer container = new ContainerBuilder(firstLine["FROM ".Length..].Trim())
            .WithEnvironment("RABBITMQ_DEFAULT_USER", "accordry_worker")
            .WithEnvironment("RABBITMQ_DEFAULT_PASS", password)
            .WithEnvironment("RABBITMQ_DEFAULT_VHOST", "accordry")
            .WithPortBinding(5672, true)
            .WithCreateParameterModifier(options =>
            {
                options.User = "rabbitmq";
                (options.HostConfig?.PortBindings?["5672/tcp"]?.Single()
                    ?? throw new InvalidOperationException("Missing RabbitMQ test port.")).HostIP = "127.0.0.1";
            })
            // Docker can accept TCP connections before RabbitMQ starts the AMQP listener.
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted(
                "rabbitmq-diagnostics", "-q", "check_protocol_listener", "amqp"))
            .Build();
        try
        {
            await container.StartAsync(token);
            return new RabbitMqFixture(container, password);
        }
        catch
        {
            await container.DisposeAsync();
            throw;
        }
    }

    public Task<IConnection> ConnectAsync(CancellationToken token)
    {
        var factory = new ConnectionFactory
        {
            HostName = "127.0.0.1",
            Port = Port,
            UserName = "accordry_worker",
            Password = Password,
            VirtualHost = "accordry",
            AutomaticRecoveryEnabled = false
        };
        return factory.CreateConnectionAsync(token);
    }

    public async Task SetRunningAsync(bool running, CancellationToken token)
    {
        // Restart just the application so existing worker processes keep the same mapped TCP port.
        string command = running ? "start_app" : "stop_app";
        ExecResult result = await container.ExecAsync(["rabbitmqctl", command], token);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"rabbitmqctl {command} exited with code {result.ExitCode}.");
        }
    }

    public ValueTask DisposeAsync()
    {
        return container.DisposeAsync();
    }
}
