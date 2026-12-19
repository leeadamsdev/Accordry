using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using Accordry.Api.Http;
using Accordry.Persistence.Authentication;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;

namespace Accordry.Api.Authentication;

internal sealed record CsrfToken(string Token);

internal static class AuthenticationEndpoints
{
    public static void MapAuthentication(this WebApplication app)
    {
        RouteGroupBuilder auth = app.MapGroup("/api/v1/auth").WithTags("Authentication");
        auth.MapGet("/csrf", GetToken).AllowAnonymous().WithName("GetCsrfToken")
            .Produces<CsrfToken>().WithAuthErrors(anonymous: true);
        auth.MapPost("/register", RegisterAsync).AllowAnonymous().WithName("RegisterAccount")
            .WithSummary("Request registration by email. Existing accounts are unchanged.")
            .Produces(202).WithAuthErrors(anonymous: true, hasBody: true);
        auth.MapPost("/verify-email", VerifyAsync).AllowAnonymous().WithName("VerifyEmail")
            .WithSummary("Verify the email and set a 15–128 character password without signing in.")
            .Produces(204).WithAuthErrors(anonymous: true, hasBody: true);
        auth.MapPost("/resend-verification", ResendAsync).AllowAnonymous().WithName("ResendVerification")
            .WithSummary("Request a fresh verification link. The response does not disclose account eligibility.")
            .Produces(202).WithAuthErrors(anonymous: true, hasBody: true);
        auth.MapPost("/forgot-password", ForgotPasswordAsync).AllowAnonymous().WithName("ForgotPassword")
            .WithSummary("Request a password reset email without disclosing account eligibility.")
            .Produces(202).WithAuthErrors(anonymous: true, hasBody: true);
        auth.MapPost("/reset-password", ResetPasswordAsync).AllowAnonymous().WithName("ResetPassword")
            .WithSummary("Redeem a single-use reset link and revoke existing sessions without signing in.")
            .Produces(204).WithAuthErrors(anonymous: true, hasBody: true);
        auth.MapPost("/login", LoginAsync).AllowAnonymous().WithName("Login")
            .WithSummary("Start a new browser session and replace any current session.")
            .Produces<AccountInfo>().WithAuthErrors(hasBody: true);
        auth.MapGet("/me", (SessionCookie cookie) => cookie.Account)
            .WithName("GetCurrentAccount").WithAuthErrors();
        auth.MapGet("/sessions", (SessionCookie cookie, SessionStore sessions, CancellationToken token) =>
            sessions.ListAsync(cookie.Current, token)).WithName("ListSessions").WithAuthErrors();
        auth.MapDelete("/sessions/{id}", RevokeAsync).WithName("RevokeSession")
            .Produces(204).Produces<ApiProblem>(404, "application/problem+json").WithAuthErrors();
        auth.MapDelete("/sessions", RevokeAllAsync).WithName("RevokeAllSessions").Produces(204).WithAuthErrors();
        auth.MapPost("/logout", LogoutAsync).WithName("Logout").Produces(204).WithAuthErrors();
    }

    private static void WithAuthErrors(this RouteHandlerBuilder route, bool anonymous = false, bool hasBody = false)
    {
        route.Produces<ApiProblem>(403, "application/problem+json")
            .Produces<ApiProblem>(503, "application/problem+json")
            .Produces<ApiProblem>(504, "application/problem+json");
        if (!anonymous)
        {
            route.Produces<ApiProblem>(401, "application/problem+json");
        }

        if (hasBody)
        {
            route.Produces<ApiProblem>(400, "application/problem+json")
                .Produces<ApiProblem>(413, "application/problem+json")
                .Produces<ApiProblem>(415, "application/problem+json")
                .Produces<ApiProblem>(429, "application/problem+json");
        }
    }

    private static CsrfToken GetToken(HttpContext context, [FromServices] IAntiforgery antiforgery)
    {
        string token = antiforgery.GetAndStoreTokens(context).RequestToken
            ?? throw new InvalidOperationException("Antiforgery token unavailable.");
        return new CsrfToken(token);
    }

    private static async Task<IResult> RegisterAsync(RegistrationEmail input, HttpContext context, AuthSettings settings,
        AccountCredentials credentials, AuthLimits limits, CancellationToken token)
    {
        if (!settings.RegistrationEnabled)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        string normalised = credentials.NormaliseEmail(input.Email);
        if (await LimitAsync(context, limits, normalised, AuthOperation.Register, token) is { } rejection)
        {
            return rejection;
        }

        await credentials.RegisterAsync(input.Email, token);
        return Results.Accepted();
    }

    private static async Task<IResult> VerifyAsync(VerifyEmailRequest input, HttpContext context,
        EmailVerification verification, AuthLimits limits, CancellationToken token)
    {
        if (await LimitAsync(context, limits, null, AuthOperation.Verify, token) is { } rejection)
        {
            return rejection;
        }

        if (ValidatePassword(input.Password) is { } invalid)
        {
            return invalid;
        }

        if (await verification.ConfirmAsync(input, token))
        {
            return Results.NoContent();
        }

        await ApiProblemWriter.WriteResponseAsync(context, 400, "invalid_verification_token");
        return Results.Empty;
    }

    private static async Task<IResult> ResendAsync(RegistrationEmail input, HttpContext context, AuthSettings settings,
        AccountCredentials credentials, EmailVerification verification, AuthLimits limits, CancellationToken token)
    {
        if (!settings.RegistrationEnabled)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        string normalised = credentials.NormaliseEmail(input.Email);
        if (await LimitAsync(context, limits, normalised, AuthOperation.Resend, token) is { } rejection)
        {
            return rejection;
        }

        await verification.ResendAsync(normalised, token);
        return Results.Accepted();
    }

    private static async Task<IResult> ForgotPasswordAsync(ForgotPasswordRequest input, HttpContext context, AuthSettings settings,
        AccountCredentials credentials, PasswordRecovery recovery, AuthLimits limits, CancellationToken token)
    {
        if (!settings.PasswordRecoveryEnabled)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        string normalised = credentials.NormaliseEmail(input.Email);
        if (await LimitAsync(context, limits, normalised, AuthOperation.ForgotPassword, token) is { } rejection)
        {
            return rejection;
        }

        await recovery.RequestAsync(normalised, token);
        return Results.Accepted();
    }

    private static async Task<IResult> ResetPasswordAsync(ResetPasswordRequest input, HttpContext context, AuthSettings settings,
        PasswordRecovery recovery, AuthLimits limits, CancellationToken token)
    {
        if (!settings.PasswordRecoveryEnabled)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (await LimitAsync(context, limits, null, AuthOperation.ResetPassword, token) is { } rejection)
        {
            return rejection;
        }

        if (ValidatePassword(input.Password) is { } invalid)
        {
            return invalid;
        }

        if (await recovery.ResetAsync(input, token))
        {
            return Results.NoContent();
        }

        await ApiProblemWriter.WriteResponseAsync(context, 400, "invalid_password_reset_token");
        return Results.Empty;
    }

    private static IResult? ValidatePassword(string password)
    {
        return AccountCredentials.IsValidPassword(password) ? null : Results.ValidationProblem(new Dictionary<string, string[]>
        {
            ["password"] = ["Use 15–128 characters, including at least one non-whitespace character."]
        });
    }

    private static async Task<IResult> LoginAsync(Credentials input, HttpContext context, SessionCookie cookie,
        AccountCredentials credentials, AuthLimits limits, SessionStore sessions, AuthenticationAudit audit, CancellationToken token)
    {
        string normalised = credentials.NormaliseEmail(input.Email);
        if (await LimitAsync(context, limits, normalised, AuthOperation.Login, token) is { } rejection)
        {
            return rejection;
        }

        Account? account = await credentials.AuthenticateAsync(input);
        if (account?.SecurityStamp is not { } stamp || account.Email is not { } email)
        {
            await audit.RecordAsync("login", "rejected", null, token);
            return Results.Unauthorized();
        }

        await limits.ReleaseAsync(normalised, token);
        if (context.User.Identity?.IsAuthenticated == true)
        {
            Session previous = cookie.Current;
            await audit.RecordAsync("replace_session", "authorised", previous.AccountId, token);
            await sessions.RevokeAsync(previous, previous.Id, token);
        }

        var session = new Session(account.Id, stamp, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)));
        await audit.RecordAsync("login", "authorised", account.Id, token);
        await sessions.CreateAsync(session, token);
        await SessionCookie.IssueAsync(context, session);
        return Results.Ok(new AccountInfo(account.Id.ToString("N"), email));
    }

    private static async Task<IResult?> LimitAsync(HttpContext context, AuthLimits limits, string? normalised,
        AuthOperation operation, CancellationToken token)
    {
        if (normalised is not null && !ValidAddress(normalised, operation))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["email"] = ["Enter a valid email address."] });
        }

        if (context.Connection.RemoteIpAddress is not { } address)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        int seconds = await limits.CheckAddressAsync(address, operation, token);
        if (seconds == 0 && normalised is not null)
        {
            seconds = await limits.CheckEmailAsync(normalised, operation, token);
        }

        if (seconds == 0)
        {
            return null;
        }

        context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    }

    private static bool ValidAddress(string email, AuthOperation operation)
    {
        return email.Length <= 256 && !email.Any(character => char.IsControl(character) || char.IsWhiteSpace(character))
            && (operation == AuthOperation.Login || (MailAddress.TryCreate(email, out MailAddress? parsed)
                && parsed.Address == email && Uri.CheckHostName(parsed.Host) != UriHostNameType.Unknown));
    }

    private static async Task<IResult> LogoutAsync(HttpContext context, SessionCookie cookie,
        SessionStore sessions, AuthenticationAudit audit, CancellationToken token)
    {
        Session session = cookie.Current;
        await audit.RecordAsync("logout", "authorised", session.AccountId, token);
        await sessions.RevokeAsync(session, session.Id, token);
        await context.SignOutAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> RevokeAsync(string id, HttpContext context, SessionCookie cookie,
        SessionStore sessions, AuthenticationAudit audit, CancellationToken token)
    {
        Session session = cookie.Current;
        if (id.Length != 32 || !id.All(char.IsAsciiHexDigit))
        {
            return Results.NotFound();
        }

        await audit.RecordAsync("revoke_session", "authorised", session.AccountId, token);
        if (!await sessions.RevokeAsync(session, id, token))
        {
            return Results.NotFound();
        }

        if (id == session.Id)
        {
            await context.SignOutAsync();
        }

        return Results.NoContent();
    }

    private static async Task<IResult> RevokeAllAsync(HttpContext context, SessionCookie cookie,
        SessionStore sessions, AuthenticationAudit audit, CancellationToken token)
    {
        Session session = cookie.Current;
        await audit.RecordAsync("revoke_all", "authorised", session.AccountId, token);
        await sessions.RevokeAllAsync(session.AccountId, session.Stamp, token);
        await context.SignOutAsync();
        return Results.NoContent();
    }
}
