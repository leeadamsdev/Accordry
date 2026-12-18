using System.Security.Claims;
using Accordry.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;

namespace Accordry.Api.Authentication;

internal sealed class SessionCookie(AccordryDbContext db, SessionStore sessions) : CookieAuthenticationEvents
{
    public Session Current
    {
        get => field ?? throw new InvalidOperationException("No authenticated session.");
        private set;
    }

    public AccountInfo Account
    {
        get => field ?? throw new InvalidOperationException("No authenticated account.");
        private set;
    }

    public static Task IssueAsync(HttpContext context, Session session)
    {
        Claim[] claims = [
            new(ClaimTypes.NameIdentifier, session.AccountId.ToString("N")),
            new("session", session.Id),
            new("stamp", session.Stamp)
        ];
        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        return context.SignInAsync(new ClaimsPrincipal(identity));
    }

    public override async Task ValidatePrincipal(CookieValidatePrincipalContext context)
    {
        ClaimsPrincipal? principal = context.Principal;
        if (principal?.FindFirstValue("session") is not { } id || principal.FindFirstValue("stamp") is not { } stamp
            || !Guid.TryParseExact(principal.FindFirstValue(ClaimTypes.NameIdentifier), "N", out Guid accountId))
        {
            context.RejectPrincipal();
            return;
        }

        var session = new Session(accountId, stamp, id);
        CancellationToken token = context.HttpContext.RequestAborted;
        if (!await sessions.TouchAsync(session, token))
        {
            context.RejectPrincipal();
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        string? email = await db.Users
            .Where(account => account.Id == accountId && account.SecurityStamp == stamp
                && account.EmailConfirmed && account.DisabledAt == null && !account.TwoFactorEnabled
                && (!account.LockoutEnabled || account.LockoutEnd == null || account.LockoutEnd <= now))
            .Select(account => account.Email).SingleOrDefaultAsync(token);
        if (email is null)
        {
            context.RejectPrincipal();
            await sessions.RevokeAsync(session, id, token);
            return;
        }

        Current = session;
        Account = new AccountInfo(accountId.ToString("N"), email);
    }

    public override Task RedirectToLogin(RedirectContext<CookieAuthenticationOptions> context)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    }

    public override Task RedirectToAccessDenied(RedirectContext<CookieAuthenticationOptions> context)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }
}
