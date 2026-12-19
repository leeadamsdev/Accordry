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
        var email = new VerificationEmail { Recipient = Recipient, Token = VerificationToken };
        email.Enqueue(api, VerificationEmail.CreateKeyRing(Keys, readOnly: false), id, expires);
        await api.SaveChangesAsync(token);
        return id;
    }

    public async Task AssertSingleMessageAsync(Guid id, CancellationToken token)
    {
        using MimeMessage message = await ReadSingleMessageAsync(token);
        Assert.Equal($"{id:N}@accordry.test", message.MessageId);
        Assert.Equal("no-reply@accordry.test", Assert.Single(message.From.Mailboxes).Address);
        Assert.Equal(Recipient, Assert.Single(message.To.Mailboxes).Address);
        Assert.Equal("Verify your Accordry email address", message.Subject);
        const string link = "https://app.example.test/verify-email#token=test%2Btoken%2F%26%3D";
        Assert.Contains(link, message.TextBody, StringComparison.Ordinal);
        Assert.Contains($"href=\"{link}\"", message.HtmlBody, StringComparison.Ordinal);
    }

    public async Task<string> ReadVerificationTokenAsync(Guid id, string recipient, CancellationToken token)
    {
        using MimeMessage message = await ReadSingleMessageAsync(token);
        Assert.Equal($"{id:N}@accordry.test", message.MessageId);
        Assert.Equal(recipient, Assert.Single(message.To.Mailboxes).Address);
        const string prefix = "https://app.example.test/verify-email#token=";
        Assert.NotNull(message.TextBody);
        string link = Assert.Single(message.TextBody.Split('\n', StringSplitOptions.TrimEntries),
            line => line.StartsWith(prefix, StringComparison.Ordinal));
        Assert.True(link.Length > prefix.Length);
        return Uri.UnescapeDataString(link[prefix.Length..]);
    }

    private async Task<MimeMessage> ReadSingleMessageAsync(CancellationToken token)
    {
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{container.GetMappedPublicPort(8025)}/api/v1/")
        };
        using var list = JsonDocument.Parse(await http.GetStringAsync("messages", token));
        Assert.Equal(1, list.RootElement.GetProperty("total").GetInt32());
        string? key = list.RootElement.GetProperty("messages")[0].GetProperty("ID").GetString();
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
