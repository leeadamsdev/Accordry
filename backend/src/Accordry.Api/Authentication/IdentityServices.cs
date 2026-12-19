using Accordry.Persistence;
using Accordry.Persistence.Authentication;

namespace Accordry.Api.Authentication;

internal static class IdentityServices
{
    public static void AddAccountIdentity(this IServiceCollection services)
    {
        services.AddIdentityCore<Account>(options =>
        {
            options.User.RequireUniqueEmail = true;
            options.SignIn.RequireConfirmedEmail = true;
            options.Password.RequiredLength = AccountCredentials.MinimumPasswordLength;
            options.Password.RequireDigit = false;
            options.Password.RequireLowercase = false;
            options.Password.RequireUppercase = false;
            options.Password.RequireNonAlphanumeric = false;
        }).AddEntityFrameworkStores<AccordryDbContext>();
    }
}
