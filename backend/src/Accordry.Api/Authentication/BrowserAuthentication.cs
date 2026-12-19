using System.Net;
using Accordry.Persistence.Authentication;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Accordry.Api.Authentication;

internal static class BrowserAuthentication
{
    public const string AntiforgeryHeader = "X-CSRF-Token";
    public const string CookieName = "__Host-Accordry";

    public static void AddBrowserAuthentication(this WebApplicationBuilder builder, bool generatingContract)
    {
        var settings = AuthSettings.Load(builder.Configuration);
        IServiceCollection services = builder.Services;
        services.AddSingleton(settings);
        services.AddSingleton<AuthLimits>();
        services.AddSingleton<SessionStore>();
        services.AddSingleton(provider => new AbsentAccount(
            new PasswordHasher<Account>(provider.GetRequiredService<IOptions<PasswordHasherOptions>>())));
        services.AddScoped<AccountCredentials>();
        services.AddScoped<EmailVerification>();
        services.AddScoped<PasswordRecovery>();
        services.AddScoped<PasswordResetRequests>();
        services.AddScoped<AuthenticationAudit>();
        services.AddScoped<SessionCookie>();

        // OpenAPI needs service binding metadata, but starting cookie and antiforgery services loads a key ring.
        if (generatingContract)
        {
            return;
        }

        services.AddSingleton(AccountMailKeys.Load(builder.Configuration, settings));
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
        {
            options.Cookie.Name = CookieName;
            options.Cookie.Path = "/";
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.ExpireTimeSpan = TimeSpan.FromSeconds(settings.LifetimeSeconds);
            options.SlidingExpiration = false;
            options.EventsType = typeof(SessionCookie);
        });
        services.AddAuthorizationBuilder().SetFallbackPolicy(new AuthorizationPolicyBuilder()
            // Preserve the router's 404 and 405 responses for requests without a matched route.
            .RequireAssertion(context => context.User.Identity?.IsAuthenticated == true
                || context.Resource is HttpContext http && http.GetEndpoint() is not RouteEndpoint)
            .Build());
        services.AddAntiforgery(options =>
        {
            options.Cookie.Name = "__Host-Accordry-CSRF";
            options.Cookie.Path = "/";
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.HttpOnly = true;
            options.HeaderName = AntiforgeryHeader;
            options.SuppressReadingTokenFromFormBody = true;
        });
    }

    public static async Task UseBrowserAuthenticationAsync(this WebApplication app)
    {
        if (app.Configuration["Http:TrustedProxy"] is { } proxy)
        {
            app.UseForwardedHeaders(await ProxyOptionsAsync(proxy));
        }

        app.Use((context, next) =>
        {
            // Probes, documentation and routing failures must never refresh a session or need Redis.
            if (context.GetEndpoint() is not RouteEndpoint || !context.Request.Path.StartsWithSegments("/api/v1"))
            {
                context.Request.Headers.Remove("Cookie");
                return next(context);
            }

            // Reject insecure requests before a supplied cookie can renew a session.
            context.Response.Headers.CacheControl = "no-store";
            if (!context.Request.IsHttps)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            }

            return next(context);
        });
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseMiddleware<BrowserRequestProtection>();
    }

    private static async Task<ForwardedHeadersOptions> ProxyOptionsAsync(string proxy)
    {
        if (string.IsNullOrWhiteSpace(proxy))
        {
            throw new InvalidOperationException("Http:TrustedProxy must be an address or hostname.");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        IPAddress[] addresses = await Dns.GetHostAddressesAsync(proxy, timeout.Token);
        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            RequireHeaderSymmetry = true,
            ForwardLimit = 1
        };
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        if (addresses.Length == 0)
        {
            throw new InvalidOperationException("Cannot resolve the trusted proxy.");
        }

        foreach (IPAddress address in addresses)
        {
            options.KnownProxies.Add(address);
        }

        return options;
    }
}

internal sealed class BrowserRequestProtection(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, IAntiforgery antiforgery)
    {
        HttpRequest request = context.Request;
        if (context.GetEndpoint() is RouteEndpoint && request.Path.StartsWithSegments("/api/v1")
            && !HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)
            && !HttpMethods.IsOptions(request.Method) && !await antiforgery.IsRequestValidAsync(context))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        await next(context);
    }
}
