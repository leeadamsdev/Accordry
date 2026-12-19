namespace Accordry.Api.Authentication;

internal sealed class AuthSettings
{
    public bool RegistrationEnabled { get; init; }
    public bool PasswordRecoveryEnabled { get; init; }
    public int PasswordResetLifetimeSeconds { get; init; } = 1800;
    public int VerificationLifetimeSeconds { get; init; } = 86400;
    public int IdleSeconds { get; init; } = 1800;
    public int LifetimeSeconds { get; init; } = 43200;

    public static AuthSettings Load(IConfiguration configuration)
    {
        AuthSettings settings = configuration.GetSection("Auth").Get<AuthSettings>() ?? new AuthSettings();
        return settings switch
        {
            { PasswordResetLifetimeSeconds: < 60 or > 3600 } =>
                throw new InvalidOperationException("Auth:PasswordResetLifetimeSeconds must be between 60 and 3600."),
            { VerificationLifetimeSeconds: < 60 or > 86400 } =>
                throw new InvalidOperationException("Auth:VerificationLifetimeSeconds must be between 60 and 86400."),
            { IdleSeconds: >= 1, LifetimeSeconds: <= 604800 } when settings.IdleSeconds <= settings.LifetimeSeconds => settings,
            _ => throw new InvalidOperationException("Auth requires 1 <= IdleSeconds <= LifetimeSeconds <= 604800.")
        };
    }
}
