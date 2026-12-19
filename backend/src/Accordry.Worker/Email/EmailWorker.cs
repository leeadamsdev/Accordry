using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Accordry.Persistence;
using Accordry.Persistence.Messaging;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Accordry.Worker.Email;

internal sealed partial class EmailWorker(IDbContextFactory<AccordryDbContext> contexts, IDataProtectionProvider keys,
    SmtpSender sender, ILogger<EmailWorker> logger, IHostApplicationLifetime host) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int delay = 1;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                bool processed = await ProcessAsync(stoppingToken);
                delay = 1;
                if (!processed)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error) when (error.GetBaseException() is TimeoutException or OperationCanceledException
                || error is NpgsqlException { IsTransient: true } or InvalidOperationException { InnerException: NpgsqlException { IsTransient: true } })
            {
                Interrupted(logger, error.GetBaseException().GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(delay + Random.Shared.NextDouble()), stoppingToken);
                delay = Math.Min(30, delay * 2);
            }
            catch (Exception error)
            {
                // Provider diagnostics can contain addresses, message text or credentials.
                Environment.ExitCode = 1;
                Fatal(logger, error.GetType().Name, error.StackTrace);
                host.StopApplication();
                return;
            }
        }
    }

    private async Task<bool> ProcessAsync(CancellationToken stoppingToken)
    {
        await using AccordryDbContext db = await contexts.CreateDbContextAsync(stoppingToken);
        var outbox = new EmailOutbox(db, () => InterruptedSubmission(logger));
        // Start the budget before acquiring ownership so slow key reads cannot extend the send window.
        using var attempt = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var acquiring = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token, stoppingToken);
        EmailClaim? claim = await outbox.ClaimAsync(acquiring.Token);
        if (claim is null)
        {
            return false;
        }

        // Drain a claimed submission on shutdown. The SMTP deadline plus result write fits the host grace period.
        using Activity? activity = WorkerTelemetry.Source.StartActivity("delivery.smtp");
        EmailOutcome outcome = await SubmitAsync(claim, attempt.Token);
        WorkerTelemetry.Submissions.Add(1, new KeyValuePair<string, object?>("outcome", outcome.ToString()));
        using var completion = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        if (!await outbox.CompleteAsync(claim, outcome, completion.Token))
        {
            LostClaim(logger);
        }
        else if (outcome is not (EmailOutcome.Accepted or EmailOutcome.Expired))
        {
            Failed(logger, outcome, claim.Attempt);
        }

        return true;
    }

    private async Task<EmailOutcome> SubmitAsync(EmailClaim claim, CancellationToken token)
    {
        VerificationEmail email;
        try
        {
            email = claim.Open(keys);
        }
        catch (Exception error) when (error is CryptographicException or JsonException)
        {
            return EmailOutcome.Unreadable;
        }

        return await sender.SendAsync(claim.Id, email.Recipient, email.Token, claim.ExpiresAt, token);
    }

    [LoggerMessage(EventId = 2010, Level = LogLevel.Warning, Message = "Email submission {Outcome} on attempt {Attempt}.")]
    private static partial void Failed(ILogger logger, EmailOutcome outcome, int attempt);

    [LoggerMessage(EventId = 2011, Level = LogLevel.Warning, Message = "Email processing interrupted ({Reason}).")]
    private static partial void Interrupted(ILogger logger, string reason);

    [LoggerMessage(EventId = 2012, Level = LogLevel.Error, Message = "Email submission claim lost. Reconcile with the relay.")]
    private static partial void LostClaim(ILogger logger);

    [LoggerMessage(EventId = 2013, Level = LogLevel.Critical, Message = "Email worker stopped ({Reason}) {Stack}")]
    private static partial void Fatal(ILogger logger, string reason, string? stack);

    [LoggerMessage(EventId = 2014, Level = LogLevel.Warning,
        Message = "Interrupted email submission marked Uncertain. Inspect --delivery-failures and reconcile with the relay.")]
    private static partial void InterruptedSubmission(ILogger logger);
}
