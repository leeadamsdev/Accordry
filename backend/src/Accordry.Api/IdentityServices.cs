using Accordry.Persistence;

namespace Accordry.Api;

internal static class IdentityServices
{
    public static void AddAccountIdentity(this IServiceCollection services)
    {
        services.AddIdentityCore<Account>(options =>
        {
            options.User.RequireUniqueEmail = true;
            options.SignIn.RequireConfirmedEmail = true;
        }).AddEntityFrameworkStores<AccordryDbContext>();
    }
}
