using System.Net;
using MailKit.Security;
using MimeKit;

namespace Accordry.Worker.Email;

internal sealed class SmtpSettings
{
    public string? Host { get; init; }
    public int? Port { get; init; }
    public string Security { get; init; } = "StartTls";
    public string? From { get; init; }
    public string? PublicOrigin { get; init; }
    public string KeyDirectory { get; init; } = string.Empty;
    public string? User { get; init; }
    public string? Password { get; init; }
    public string? PasswordFile { get; init; }
    public int TimeoutSeconds { get; init; } = 10;

    public async Task<SmtpSender> CreateSenderAsync(CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(Host) || Uri.CheckHostName(Host) == UriHostNameType.Unknown
            || Port is < 1 or > 65535 || TimeoutSeconds is < 1 or > 15)
        {
            throw new InvalidOperationException("Invalid SMTP host, port or timeout.");
        }

        if (!Path.IsPathFullyQualified(KeyDirectory) || !Directory.Exists(KeyDirectory))
        {
            throw new InvalidOperationException("Smtp:KeyDirectory requires an existing absolute directory.");
        }

        MailboxAddress from = VerificationTemplate.ParseMailbox(From)
            ?? throw new InvalidOperationException("Smtp:From requires a single email address.");
        if (!Uri.TryCreate(PublicOrigin, UriKind.Absolute, out Uri? origin) || !origin.IsWellFormedOriginalString()
            || origin.Scheme != Uri.UriSchemeHttps || origin.Port == 0 || !HasOnlyAuthority(origin))
        {
            throw new InvalidOperationException("Smtp:PublicOrigin requires an HTTPS origin without credentials, path, query or fragment.");
        }

        (SecureSocketOptions security, int defaultPort) = Security switch
        {
            "StartTls" => (SecureSocketOptions.StartTls, 587),
            "SslOnConnect" => (SecureSocketOptions.SslOnConnect, 465),
            "Local" when Host is "mailpit" or "localhost" or "127.0.0.1" or "::1" => (SecureSocketOptions.None, 1025),
            _ => throw new InvalidOperationException("Use StartTls, SslOnConnect or Local for Mailpit or loopback.")
        };
        NetworkCredential? credentials = await ReadCredentialsAsync(security, token);
        return new SmtpSender(Host, Port ?? defaultPort, security, credentials, from, origin, TimeSpan.FromSeconds(TimeoutSeconds));
    }

    private static bool HasOnlyAuthority(Uri origin)
    {
        // Check the raw input because Uri collapses paths such as /a/.. to /.
        ReadOnlySpan<char> authority = origin.OriginalString.AsSpan("https://".Length);
        if (authority.EndsWith('/'))
        {
            authority = authority[..^1];
        }

        return !authority.EndsWith(':') && !authority.ContainsAny("/@?#");
    }

    private async Task<NetworkCredential?> ReadCredentialsAsync(SecureSocketOptions security, CancellationToken token)
    {
        if (User is null && Password is null && PasswordFile is null)
        {
            return null;
        }

        if (security == SecureSocketOptions.None || string.IsNullOrWhiteSpace(User) || User.Any(char.IsControl)
            || (Password is null) == (PasswordFile is null))
        {
            throw new InvalidOperationException("SMTP authentication requires TLS, a user and either a password or a password file.");
        }

        string? password = PasswordFile is null ? Password : (await File.ReadAllTextAsync(PasswordFile, token)).TrimEnd('\r', '\n');
        return string.IsNullOrWhiteSpace(password)
            ? throw new InvalidOperationException("Empty SMTP password.")
            : new NetworkCredential(User, password);
    }
}
