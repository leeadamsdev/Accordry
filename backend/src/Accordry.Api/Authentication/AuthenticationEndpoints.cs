using System.Globalization;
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
            .WithSummary("Register an unconfirmed account when enabled. Passwords require 15–128 characters.")
            .Produces(202).WithAuthErrors(anonymous: true, credentials: true);
        auth.MapPost("/login", LoginAsync).AllowAnonymous().WithName("Login")
            .WithSummary("Start a new browser session and replace any current session.")
            .Produces<AccountInfo>().WithAuthErrors(credentials: true);
        auth.MapGet("/me", (SessionCookie cookie) => cookie.Account)
            .WithName("GetCurrentAccount").WithAuthErrors();
        auth.MapGet("/sessions", (SessionCookie cookie, SessionStore sessions, CancellationToken token) =>
            sessions.ListAsync(cookie.Current, token)).WithName("ListSessions").WithAuthErrors();
        auth.MapDelete("/sessions/{id}", RevokeAsync).WithName("RevokeSession")
            .Produces(204).Produces<ApiProblem>(404, "application/problem+json").WithAuthErrors();
        auth.MapDelete("/sessions", RevokeAllAsync).WithName("RevokeAllSessions").Produces(204).WithAuthErrors();
        auth.MapPost("/logout", LogoutAsync).WithName("Logout").Produces(204).WithAuthErrors();
    }

    private static void WithAuthErrors(this RouteHandlerBuilder route, bool anonymous = false, bool credentials = false)
    {
        route.Produces<ApiProblem>(403, "application/problem+json")
            .Produces<ApiProblem>(503, "application/problem+json")
            .Produces<ApiProblem>(504, "application/problem+json");
        if (!anonymous)
        {
            route.Produces<ApiProblem>(401, "application/problem+json");
        }

        if (credentials)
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

    private static async Task<IResult> RegisterAsync(Credentials input, HttpContext context, AuthSettings settings,
        AccountCredentials credentials, AuthLimits limits, CancellationToken token)
    {
        if (!settings.RegistrationEnabled)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!AccountCredentials.IsValidPassword(input.Password))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["password"] = ["Use 15–128 characters, including at least one non-whitespace character."]
            });
        }

        string normalised = credentials.NormaliseEmail(input.Email);
        if (await LimitAsync(context, limits, normalised, true, token) is { } rejection)
        {
            return rejection;
        }

        await credentials.RegisterAsync(input);
        return Results.Accepted();
    }

    private static async Task<IResult> LoginAsync(Credentials input, HttpContext context, SessionCookie cookie,
        AccountCredentials credentials, AuthLimits limits, SessionStore sessions, AuthenticationAudit audit, CancellationToken token)
    {
        string normalised = credentials.NormaliseEmail(input.Email);
        if (await LimitAsync(context, limits, normalised, false, token) is { } rejection)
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

    private static async Task<IResult?> LimitAsync(HttpContext context, AuthLimits limits, string normalised,
        bool registration, CancellationToken token)
    {
        if (normalised.Length > 256 || normalised.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["email"] = ["Enter a valid email address."] });
        }

        if (context.Connection.RemoteIpAddress is not { } address)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        int seconds = await limits.CheckAddressAsync(address, registration, token);
        if (seconds == 0)
        {
            seconds = await limits.CheckEmailAsync(normalised, registration, token);
        }

        if (seconds == 0)
        {
            return null;
        }

        context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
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
        await sessions.RevokeAllAsync(session, token);
        await context.SignOutAsync();
        return Results.NoContent();
    }
}
