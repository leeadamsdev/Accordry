using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace Accordry.Api.Authentication;

// Keep the original verification ticket's field names and purpose across upgrades.
internal sealed record AccountLink(Guid AccountId, Guid DeliveryId, string Email, string SecurityStamp);

internal sealed class AccountLinks
{
    private readonly ITimeLimitedDataProtector _protector;

    private AccountLinks(IDataProtectionProvider protection, string purpose)
    {
        _protector = protection.CreateProtector(purpose).ToTimeLimitedDataProtector();
    }

    public static AccountLinks Verification(IDataProtectionProvider protection)
    {
        return new AccountLinks(protection, "Accordry.VerifyEmail.v1");
    }

    public static AccountLinks PasswordReset(IDataProtectionProvider protection)
    {
        return new AccountLinks(protection, "Accordry.ResetPassword.v1");
    }

    public string Issue(AccountLink ticket, DateTimeOffset expires)
    {
        return _protector.Protect(JsonSerializer.Serialize(ticket), expires);
    }

    public AccountLink? Read(string value)
    {
        try
        {
            return JsonSerializer.Deserialize<AccountLink>(_protector.Unprotect(value));
        }
        catch (Exception error) when (error is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }
}
