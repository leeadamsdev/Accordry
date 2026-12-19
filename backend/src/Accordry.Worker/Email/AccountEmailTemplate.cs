using System.Globalization;
using System.Text.Encodings.Web;
using Accordry.Persistence.Messaging;
using MimeKit;

namespace Accordry.Worker.Email;

internal static class AccountEmailTemplate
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
        AccountEmail email, DateTimeOffset expiresAt)
    {
        string subject = email.Kind switch
        {
            EmailKind.Verification => "Verify your Accordry email address",
            EmailKind.PasswordReset => "Reset your Accordry password",
            EmailKind.PasswordChanged => "Your Accordry password has been reset",
            _ => throw new ArgumentOutOfRangeException(nameof(email))
        };
        BodyBuilder body = email.Kind == EmailKind.PasswordChanged
            ? PasswordChanged()
            : Link(email, origin, expiresAt, subject);
        return new MimeMessage
        {
            MessageId = $"{id:N}@{from.Domain}",
            From = { from },
            To = { recipient },
            Subject = subject,
            Body = body.ToMessageBody()
        };
    }

    private static BodyBuilder Link(AccountEmail email, Uri origin, DateTimeOffset expiresAt, string subject)
    {
        bool reset = email.Kind == EmailKind.PasswordReset;
        string path = reset ? "/reset-password" : "/verify-email";
        string action = reset ? "Reset my password" : "Verify my email address";
        string advice = reset
            ? "If you didn't request a password reset, ignore this email. Your password will stay the same."
            : "If you didn't request an Accordry account, ignore this email.";
        string token = email.Token ?? throw new InvalidOperationException("Missing link token.");
        string link = new Uri(origin, path + "#token=" + Uri.EscapeDataString(token)).AbsoluteUri;
        string expiry = expiresAt.UtcDateTime.ToString("d MMMM yyyy 'at' HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        return new BodyBuilder
        {
            TextBody = $"""
                {subject}

                {link}

                The link expires on {expiry}.
                {advice}
                """,
            HtmlBody = $"""
                <!doctype html>
                <html lang="en">
                <body>
                <h1>{subject}</h1>
                <p><a href="{HtmlEncoder.Default.Encode(link)}">{action}</a></p>
                <p>The link expires on {expiry}.</p>
                <p>{advice}</p>
                </body>
                </html>
                """
        };
    }

    private static BodyBuilder PasswordChanged()
    {
        const string notice = "Your Accordry password has been reset. All previous sessions have been signed out.";
        const string advice = "If you didn't reset your password, secure your email account and contact your administrator immediately.";
        return new BodyBuilder
        {
            TextBody = $"{notice}\n\n{advice}",
            HtmlBody = $"""
                <!doctype html>
                <html lang="en">
                <body>
                <p>{notice}</p>
                <p>{advice}</p>
                </body>
                </html>
                """
        };
    }
}
