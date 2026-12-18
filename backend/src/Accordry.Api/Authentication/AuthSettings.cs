namespace Accordry.Api.Authentication;

internal sealed class AuthSettings
{
    public bool RegistrationEnabled { get; init; }
    public int IdleSeconds { get; init; } = 1800;
    public int LifetimeSeconds { get; init; } = 43200;

    public static AuthSettings Load(IConfiguration configuration)
    {
        AuthSettings settings = configuration.GetSection("Auth").Get<AuthSettings>() ?? new AuthSettings();
        return settings.IdleSeconds >= 1 && settings.IdleSeconds <= settings.LifetimeSeconds
            && settings.LifetimeSeconds <= 604800
            ? settings
            : throw new InvalidOperationException("Auth requires 1 <= IdleSeconds <= LifetimeSeconds <= 604800.");
    }
}
