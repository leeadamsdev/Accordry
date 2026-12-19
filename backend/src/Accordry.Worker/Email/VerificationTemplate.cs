using System.Globalization;
using System.Text.Encodings.Web;
using MimeKit;

namespace Accordry.Worker.Email;

internal static class VerificationTemplate
{
    public static MailboxAddress? ParseMailbox(string? address)
    {
        return address is { Length: > 0 and <= 320 } && !address.Any(char.IsControl) && !address.Any(char.IsWhiteSpace)
            && MailboxAddress.TryParse(address, out MailboxAddress? mailbox) && mailbox.Address == address
            && Uri.CheckHostName(mailbox.Domain) != UriHostNameType.Unknown
            ? mailbox
            : null;
    }

    public static MimeMessage Create(Guid id, MailboxAddress from, MailboxAddress recipient, Uri origin,
        string verificationToken, DateTimeOffset expiresAt)
    {
        string link = new Uri(origin, "/verify-email#token=" + Uri.EscapeDataString(verificationToken)).AbsoluteUri;
        string expiry = expiresAt.UtcDateTime.ToString("d MMMM yyyy 'at' HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        var body = new BodyBuilder
        {
            TextBody = $"""
                Follow this link to verify your email address for Accordry.

                {link}

                The link expires on {expiry}.
                If you didn't request an Accordry account, ignore this email.
                """,
            HtmlBody = $"""
                <!doctype html>
                <html lang="en">
                <body>
                <h1>Verify your Accordry email address</h1>
                <p><a href="{HtmlEncoder.Default.Encode(link)}">Verify my email address</a></p>
                <p>The link expires on {expiry}.</p>
                <p>If you didn't request an Accordry account, ignore this email.</p>
                </body>
                </html>
                """
        };
        return new MimeMessage
        {
            MessageId = $"{id:N}@{from.Domain}",
            From = { from },
            To = { recipient },
            Subject = "Verify your Accordry email address",
            Body = body.ToMessageBody()
        };
    }
}
