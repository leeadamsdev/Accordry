using System.Net;
using System.Net.Sockets;
using Accordry.Persistence.Messaging;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace Accordry.Worker.Email;

internal sealed class SmtpSender(string host, int port, SecureSocketOptions security, NetworkCredential? credentials,
    MailboxAddress from, Uri origin, TimeSpan timeout)
{
    public async Task<EmailOutcome> SendAsync(Guid id, string recipient, string verificationToken,
        DateTimeOffset expiresAt, CancellationToken token)
    {
        TimeSpan remaining = expiresAt - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            return EmailOutcome.Expired;
        }

        if (VerificationTemplate.ParseMailbox(recipient) is not { } mailbox)
        {
            return EmailOutcome.Rejected;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(remaining < timeout ? remaining : timeout);
        using var client = new SmtpClient { Timeout = (int)timeout.TotalMilliseconds };
        using MimeMessage message = VerificationTemplate.Create(id, from, mailbox, origin, verificationToken, expiresAt);
        var request = new Submission(message, expiresAt, deadline.Token);
        try
        {
            await client.ConnectAsync(host, port, security, deadline.Token);
            if (credentials is not null)
            {
                await client.AuthenticateAsync(credentials, deadline.Token);
            }

            await client.SendAsync(request, deadline.Token);
            await client.DisconnectAsync(quit: true, deadline.Token);
            return EmailOutcome.Accepted;
        }
        catch (Exception error) when (error is IOException or SocketException or TimeoutException or OperationCanceledException
            or ProtocolException or SmtpCommandException or ServiceNotConnectedException or ServiceNotAuthenticatedException
            or AuthenticationException or SslHandshakeException or NotSupportedException or SmtpUtf8AddressException)
        {
            // SMTP responses and exception messages can contain addresses or credentials.
            return request.Failure(error);
        }
    }

    private sealed class Submission(MimeMessage message, DateTimeOffset expiresAt, CancellationToken deadline) : SendRequest(message)
    {
        private bool _started;
        private bool _accepted;

        // MailKit calls this after negotiating the envelope, immediately before writing the body.
        public override void OnStarted(IMailTransport transport)
        {
            deadline.ThrowIfCancellationRequested();
            if (DateTimeOffset.UtcNow >= expiresAt)
            {
                throw new TimeoutException("Verification link expired before submission.");
            }

            _started = true;
        }

        public override void OnCompleted(IMailTransport transport, SendResult result)
        {
            _accepted = true;
        }

        public EmailOutcome Failure(Exception error)
        {
            if (_accepted)
            {
                return EmailOutcome.Accepted;
            }

            SmtpCommandException? command = error as SmtpCommandException ?? error.InnerException as SmtpCommandException;
            return (int?)command?.StatusCode switch
            {
                >= 400 and < 500 => EmailOutcome.TemporaryFailure,
                >= 500 and < 600 => EmailOutcome.Rejected,
                _ when _started => EmailOutcome.Uncertain,
                _ when DateTimeOffset.UtcNow >= expiresAt => EmailOutcome.Expired,
                _ when error is IOException or SocketException or TimeoutException or OperationCanceledException
                    or ProtocolException or ServiceNotConnectedException => EmailOutcome.TemporaryFailure,
                _ => EmailOutcome.Rejected
            };
        }
    }
}
