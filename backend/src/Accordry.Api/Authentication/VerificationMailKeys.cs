using Accordry.Persistence.Messaging;
using Microsoft.AspNetCore.DataProtection;

namespace Accordry.Api.Authentication;

// Keep the mail payload ring out of the default authentication provider registration.
internal sealed class VerificationMailKeys
{
    private VerificationMailKeys(IDataProtectionProvider? keys)
    {
        Provider = keys;
    }

    private IDataProtectionProvider? Provider { get; }

    public IDataProtectionProvider Keys => Provider ?? throw new InvalidOperationException("Registration is disabled.");

    public static VerificationMailKeys Load(IConfiguration configuration, AuthSettings settings)
    {
        if (!settings.RegistrationEnabled)
        {
            return new VerificationMailKeys(null);
        }

        string? path = configuration["Email:KeyDirectory"];
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !Directory.Exists(path))
        {
            throw new InvalidOperationException("Registration requires an existing absolute Email:KeyDirectory.");
        }

        IDataProtectionProvider keys = VerificationEmail.CreateKeyRing(new DirectoryInfo(path), readOnly: false);
        // Fail at startup if the application cannot create or load its delivery keys.
        keys.CreateProtector("Accordry.Email.Startup").Protect("ready");
        return new VerificationMailKeys(keys);
    }
}
