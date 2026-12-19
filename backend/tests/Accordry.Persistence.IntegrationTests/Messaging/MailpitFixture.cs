using System.Text.Json;
using Accordry.Persistence.Authentication;
using Accordry.Persistence.Messaging;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.EntityFrameworkCore;
using MimeKit;
using Xunit;

namespace Accordry.Persistence.IntegrationTests.Messaging;

internal sealed class MailpitFixture(IContainer container) : IAsyncDisposable
{
    public const string Recipient = "recipient@example.test";
    public const string VerificationToken = "test+token/&=";
    private static readonly string[] Ports = ["1025/tcp", "8025/tcp"];

    public DirectoryInfo Keys { get; } = Directory.CreateTempSubdirectory();
    public int Port => container.GetMappedPublicPort(1025);

    public static async Task<MailpitFixture> StartAsync(CancellationToken token)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "mailpit.Dockerfile");
        string image = (await File.ReadAllLinesAsync(path, token))[0];
        if (!image.StartsWith("FROM axllent/mailpit:", StringComparison.Ordinal) || !image.Contains("@sha256:", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Expected digest-pinned Mailpit.");
        }

        IContainer inbox = new ContainerBuilder(image["FROM ".Length..])
            .WithEnvironment("MP_DISABLE_VERSION_CHECK", "true")
            .WithEnvironment("MP_SMTP_DISABLE_RDNS", "true")
            .WithPortBinding(1025, true)
            .WithPortBinding(8025, true)
            .WithCreateParameterModifier(options =>
            {
                options.User = "65532";
                foreach (string port in Ports)
                {
                    (options.HostConfig?.PortBindings?[port]?.Single()
                        ?? throw new InvalidOperationException("Missing Mailpit port.")).HostIP = "127.0.0.1";
                }
            })
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted("/mailpit", "readyz"))
            .Build();
        try
        {
            await inbox.StartAsync(token);
            return new MailpitFixture(inbox);
        }
        catch
        {
            await inbox.DisposeAsync();
            throw;
        }
    }

    public async Task<Guid> QueueVerificationAsync(PostgresFixture postgres, CancellationToken token)
    {
        await using var api = new AccordryDbContext(new DbContextOptionsBuilder<AccordryDbContext>()
            .UseNpgsql(postgres.ApiConnectionString).Options);
        var id = Guid.NewGuid();
        string name = Guid.NewGuid().ToString("N");
        var account = new Account
        {
            Id = Guid.NewGuid(),
            UserName = name,
            NormalizedUserName = name.ToUpperInvariant(),
            Email = Recipient,
            NormalizedEmail = Recipient.ToUpperInvariant()
        };
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset expires = now.AddMinutes(5);
        api.Add(account);
        api.Add(new PendingVerification(account.Id, id, now, expires));
        var email = AccountEmail.Verification(Recipient, VerificationToken);
        email.Enqueue(api, AccountEmail.CreateKeyRing(Keys, readOnly: false), id, expires);
        await api.SaveChangesAsync(token);
        return id;
    }

    public static async Task WaitForSubmissionAsync(AccordryDbContext db, Guid id, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var outbox = new DeliveryOutbox(db);
        while (true)
        {
            DeliveryStatus? status = await outbox.FindAsync(id, timeout.Token);
            Assert.NotNull(status);
            Assert.NotEqual(DeliveryState.Failed, status.State);
            if (status.EmailState is not (EmailState.Queued or EmailState.Sending))
            {
                Assert.Equal(EmailState.Accepted, status.EmailState);
                Assert.Equal(1, status.EmailAttempts);
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
        }
    }

    public async Task AssertSingleMessageAsync(Guid id, CancellationToken token)
    {
        using MimeMessage message = await ReadMessageAsync("Verify your Accordry email address", 1, token);
        Assert.Equal($"{id:N}@accordry.test", message.MessageId);
        Assert.Equal("no-reply@accordry.test", Assert.Single(message.From.Mailboxes).Address);
        Assert.Equal(Recipient, Assert.Single(message.To.Mailboxes).Address);
        Assert.Equal("Verify your Accordry email address", message.Subject);
        const string link = "https://app.example.test/verify-email#token=test%2Btoken%2F%26%3D";
        Assert.Contains(link, message.TextBody, StringComparison.Ordinal);
        Assert.Contains($"href=\"{link}\"", message.HtmlBody, StringComparison.Ordinal);
    }

    public Task<string> ReadVerificationTokenAsync(Guid id, string recipient, CancellationToken token)
    {
        return ReadLinkAsync(id, recipient, "Verify your Accordry email address", "verify-email", token);
    }

    public Task<string> ReadResetTokenAsync(Guid id, string recipient, CancellationToken token)
    {
        return ReadLinkAsync(id, recipient, "Reset your Accordry password", "reset-password", token);
    }

    private async Task<string> ReadLinkAsync(Guid id, string recipient, string subject, string path, CancellationToken token)
    {
        using MimeMessage message = await ReadMessageAsync(subject, 1, token);
        Assert.Equal($"{id:N}@accordry.test", message.MessageId);
        Assert.Equal(recipient, Assert.Single(message.To.Mailboxes).Address);
        string prefix = $"https://app.example.test/{path}#token=";
        Assert.NotNull(message.TextBody);
        string link = Assert.Single(message.TextBody.Split('\n', StringSplitOptions.TrimEntries),
            line => line.StartsWith(prefix, StringComparison.Ordinal));
        Assert.True(link.Length > prefix.Length);
        Assert.Contains($"href=\"{link}\"", message.HtmlBody, StringComparison.Ordinal);
        return Uri.UnescapeDataString(link[prefix.Length..]);
    }

    public async Task<MimeMessage> ReadMessageAsync(string subject, int expectedTotal, CancellationToken token)
    {
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{container.GetMappedPublicPort(8025)}/api/v1/")
        };
        using var list = JsonDocument.Parse(await http.GetStringAsync("messages", token));
        Assert.Equal(expectedTotal, list.RootElement.GetProperty("total").GetInt32());
        JsonElement match = Assert.Single(list.RootElement.GetProperty("messages").EnumerateArray(),
            item => item.GetProperty("Subject").GetString() == subject);
        string? key = match.GetProperty("ID").GetString();
        await using Stream raw = await http.GetStreamAsync($"message/{key}/raw", token);
        return await MimeMessage.LoadAsync(raw, token);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await container.DisposeAsync();
        }
        finally
        {
            Keys.Delete(recursive: true);
        }
    }
}
