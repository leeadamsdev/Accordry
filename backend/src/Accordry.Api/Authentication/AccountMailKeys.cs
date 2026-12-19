using Accordry.Persistence.Messaging;
using Microsoft.AspNetCore.DataProtection;

namespace Accordry.Api.Authentication;

// Keep the mail payload ring out of the default authentication provider registration.
internal sealed class AccountMailKeys
{
    private AccountMailKeys(IDataProtectionProvider? keys)
    {
        Provider = keys;
    }

    private IDataProtectionProvider? Provider { get; }

    public IDataProtectionProvider Keys => Provider ?? throw new InvalidOperationException("Account email is disabled.");

    public static AccountMailKeys Load(IConfiguration configuration, AuthSettings settings)
    {
        if (!settings.RegistrationEnabled && !settings.PasswordRecoveryEnabled)
        {
            return new AccountMailKeys(null);
        }

        string? path = configuration["Email:KeyDirectory"];
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !Directory.Exists(path))
        {
            throw new InvalidOperationException("Account email requires an existing absolute Email:KeyDirectory.");
        }

        IDataProtectionProvider keys = AccountEmail.CreateKeyRing(new DirectoryInfo(path), readOnly: false);
        // Fail at startup if the application cannot create or load its delivery keys.
        keys.CreateProtector("Accordry.Email.Startup").Protect("ready");
        return new AccountMailKeys(keys);
    }
}
