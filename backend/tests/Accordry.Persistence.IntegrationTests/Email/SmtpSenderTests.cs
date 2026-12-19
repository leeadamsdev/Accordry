using System.Net;
using System.Net.Sockets;
using System.Text;
using Accordry.Persistence.Messaging;
using Accordry.Worker.Email;
using Xunit;

namespace Accordry.Persistence.IntegrationTests.Email;

public sealed class SmtpSenderTests
{
    [Theory]
    [InlineData("250 queued", EmailOutcome.Accepted)]
    [InlineData("451 try later", EmailOutcome.TemporaryFailure)]
    [InlineData("550 rejected", EmailOutcome.Rejected)]
    [InlineData(null, EmailOutcome.Uncertain)]
    public async Task FinalReplyDeterminesWhetherResubmissionIsSafe(string? reply, EmailOutcome expected)
    {
        EmailOutcome result = await AttemptAsync("Local", (reader, writer, token) => ReplyAfterBodyAsync(reader, writer, reply, token));
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("StartTls", EmailOutcome.Rejected)]
    [InlineData("Local", EmailOutcome.TemporaryFailure)]
    public async Task MissingTlsIsRejectedAndConnectionLossBeforeDataIsRetryable(string security, EmailOutcome expected)
    {
        EmailOutcome result = await AttemptAsync(security, async (reader, _, token) =>
        {
            string? command = await reader.ReadLineAsync(token);
            if (security == "StartTls")
            {
                Assert.Null(command);
            }
            else
            {
                Assert.StartsWith("MAIL FROM:", command, StringComparison.Ordinal);
            }
        });
        Assert.Equal(expected, result);
    }

    private static async Task<EmailOutcome> AttemptAsync(string security, Func<StreamReader, StreamWriter, CancellationToken, Task> respond)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var settings = new SmtpSettings
        {
            Host = "127.0.0.1",
            Port = ((IPEndPoint)listener.LocalEndpoint).Port,
            Security = security,
            From = "no-reply@accordry.test",
            PublicOrigin = "https://app.example.test",
            KeyDirectory = AppContext.BaseDirectory,
            TimeoutSeconds = 5
        };
        SmtpSender sender = await settings.CreateSenderAsync(timeout.Token);
        Task<EmailOutcome> attempt = sender.SendAsync(Guid.NewGuid(), AccountEmail.Verification("alice@example.test", "test-token"),
            DateTimeOffset.UtcNow.AddMinutes(5), timeout.Token);
        await Task.WhenAll(attempt, ServeAsync(timeout.Token));
        return await attempt;

        async Task ServeAsync(CancellationToken token)
        {
            using TcpClient connection = await listener.AcceptTcpClientAsync(token);
            using var reader = new StreamReader(connection.GetStream());
            await using var writer = new StreamWriter(connection.GetStream(), Encoding.ASCII) { AutoFlush = true, NewLine = "\r\n" };
            await writer.WriteLineAsync("220 test ready".AsMemory(), token);
            Assert.StartsWith("EHLO ", await reader.ReadLineAsync(token), StringComparison.Ordinal);
            await writer.WriteLineAsync("250 test".AsMemory(), token);
            await respond(reader, writer, token);
        }
    }

    private static async Task ReplyAfterBodyAsync(StreamReader reader, StreamWriter writer, string? reply, CancellationToken token)
    {
        Assert.StartsWith("MAIL FROM:", await reader.ReadLineAsync(token), StringComparison.Ordinal);
        await writer.WriteLineAsync("250 ok".AsMemory(), token);
        Assert.StartsWith("RCPT TO:", await reader.ReadLineAsync(token), StringComparison.Ordinal);
        await writer.WriteLineAsync("250 ok".AsMemory(), token);
        Assert.Equal("DATA", await reader.ReadLineAsync(token));
        await writer.WriteLineAsync("354 send".AsMemory(), token);
        string? line;
        do
        {
            line = await reader.ReadLineAsync(token);
            Assert.NotNull(line);
        }
        while (line != ".");

        // Close without answering QUIT or RSET. Neither should overwrite the submission result.
        if (reply is not null)
        {
            await writer.WriteLineAsync(reply.AsMemory(), token);
        }
    }
}
