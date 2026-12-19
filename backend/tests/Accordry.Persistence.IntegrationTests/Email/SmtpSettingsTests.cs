using Accordry.Persistence.Messaging;
using Accordry.Worker.Email;
using MimeKit;
using Xunit;

namespace Accordry.Persistence.IntegrationTests.Email;

public sealed class SmtpSettingsTests
{
    [Theory]
    [InlineData("http://app.example.test")]
    [InlineData("https://app.example.test:0")]
    [InlineData("https://user@app.example.test")]
    [InlineData("https://app.example.test/email")]
    [InlineData("https://app.example.test/email/..")]
    [InlineData("https://@app.example.test")]
    [InlineData("https://app.example.test/?return=other")]
    [InlineData("https://app.example.test/#token=other")]
    public async Task OnlyAnHttpsOriginCanSupplyAccountLinks(string origin)
    {
        var settings = new SmtpSettings
        {
            Host = "relay.example.test",
            From = "no-reply@accordry.test",
            PublicOrigin = origin,
            KeyDirectory = AppContext.BaseDirectory
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => settings.CreateSenderAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("relay.example.test", "Local", null, null, null)]
    [InlineData("relay.example.test", "Auto", null, null, null)]
    [InlineData("mailpit", "Local", "user", "unused", null)]
    [InlineData("127.0.0.1", "Local", "user", null, "unused")]
    [InlineData("relay.example.test", "StartTls", null, "unused", null)]
    [InlineData("relay.example.test", "StartTls", "user", null, null)]
    [InlineData("relay.example.test", "SslOnConnect", "user", "unused", "unused")]
    public async Task InsecureOrIncompleteConfigurationFailsBeforeConnecting(
        string host, string security, string? user, string? password, string? file)
    {
        var settings = new SmtpSettings
        {
            Host = host,
            Security = security,
            User = user,
            Password = password,
            PasswordFile = file,
            From = "no-reply@accordry.test",
            PublicOrigin = "https://app.example.test",
            KeyDirectory = AppContext.BaseDirectory
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => settings.CreateSenderAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("alice@example.test\r\nBcc:bob@example.test")]
    [InlineData("alice@example.test,bob@example.test")]
    [InlineData("Alice <alice@example.test>")]
    [InlineData("alice")]
    public void OnlyOneBareMailboxIsAllowed(string address)
    {
        Assert.Null(AccountEmailTemplate.ParseMailbox(address));
    }

    [Theory]
    [InlineData(EmailKind.Verification, "verify-email")]
    [InlineData(EmailKind.PasswordReset, "reset-password")]
    public void BothBodiesUseAnEscapedFragmentAndTheSameUtcExpiry(EmailKind kind, string path)
    {
        var id = Guid.NewGuid();
        var from = MailboxAddress.Parse("no-reply@accordry.test");
        var to = MailboxAddress.Parse("alice@example.test");
        var expiresAt = new DateTimeOffset(2026, 6, 15, 10, 30, 0, TimeSpan.FromHours(1));
        const string token = "a+/&b=<>#";
        AccountEmail email = kind == EmailKind.Verification
            ? AccountEmail.Verification(to.Address, token)
            : AccountEmail.PasswordReset(to.Address, token);
        using MimeMessage message = AccountEmailTemplate.Create(id, from, to, new Uri("https://app.example.test:8443"),
            email, expiresAt);
        string link = $"https://app.example.test:8443/{path}#token=a%2B%2F%26b%3D%3C%3E%23";
        const string expiry = "15 June 2026 at 09:30:00 UTC";
        Assert.Equal($"{id:N}@accordry.test", message.MessageId);
        Assert.Contains(link, message.TextBody, StringComparison.Ordinal);
        Assert.Contains($"href=\"{link}\"", message.HtmlBody, StringComparison.Ordinal);
        Assert.Contains(expiry, message.TextBody, StringComparison.Ordinal);
        Assert.Contains(expiry, message.HtmlBody, StringComparison.Ordinal);
    }
}
