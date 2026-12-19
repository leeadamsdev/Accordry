using System.Text.Json;
using Accordry.Api.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Xunit;

namespace Accordry.Api.IntegrationTests.Authentication;

public sealed class AccountLinksTests
{
    [Fact]
    public void OriginalVerificationTicketsRemainValidOnlyForVerification()
    {
        var keys = new EphemeralDataProtectionProvider();
        var original = new
        {
            AccountId = Guid.NewGuid(),
            DeliveryId = Guid.NewGuid(),
            Email = "owner@example.test",
            SecurityStamp = Guid.NewGuid().ToString("N")
        };
        string value = keys.CreateProtector("Accordry.VerifyEmail.v1").ToTimeLimitedDataProtector()
            .Protect(JsonSerializer.Serialize(original), DateTimeOffset.UtcNow.AddHours(1));
        AccountLink? ticket = AccountLinks.Verification(keys).Read(value);
        Assert.NotNull(ticket);
        Assert.Equal(original.AccountId, ticket.AccountId);
        Assert.Equal(original.DeliveryId, ticket.DeliveryId);
        Assert.Equal(original.Email, ticket.Email);
        Assert.True(original.SecurityStamp == ticket.SecurityStamp);
        Assert.Null(AccountLinks.PasswordReset(keys).Read(value));
    }

    [Fact]
    public void RecoveryTicketsExpireIndependentlyOfTheDatabaseRecord()
    {
        var keys = new EphemeralDataProtectionProvider();
        var links = AccountLinks.PasswordReset(keys);
        var ticket = new AccountLink(Guid.NewGuid(), Guid.NewGuid(), "owner@example.test", Guid.NewGuid().ToString("N"));
        string expired = links.Issue(ticket, DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.Null(links.Read(expired));
    }
}
