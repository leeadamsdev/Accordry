using Accordry.Api.Authentication;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Accordry.Api.IntegrationTests.Authentication;

public sealed class AuthSettingsTests
{
    [Fact]
    public void DefaultsDisableRegistrationAndLimitSessions()
    {
        using var configuration = new ConfigurationManager();
        var settings = AuthSettings.Load(configuration);
        Assert.False(settings.RegistrationEnabled);
        Assert.Equal(86400, settings.VerificationLifetimeSeconds);
        Assert.Equal(1800, settings.IdleSeconds);
        Assert.Equal(43200, settings.LifetimeSeconds);
    }

    [Theory]
    [InlineData("59")]
    [InlineData("86401")]
    public void VerificationLifetimeIsBounded(string seconds)
    {
        using var configuration = new ConfigurationManager();
        configuration["Auth:VerificationLifetimeSeconds"] = seconds;
        Assert.Throws<InvalidOperationException>(() => AuthSettings.Load(configuration));
    }

    [Fact]
    public void EnablingRegistrationRequiresExplicitSharedMailKeys()
    {
        using var configuration = new ConfigurationManager();
        configuration["Auth:RegistrationEnabled"] = "true";
        var settings = AuthSettings.Load(configuration);
        Assert.Throws<InvalidOperationException>(() => VerificationMailKeys.Load(configuration, settings));
        configuration["Email:KeyDirectory"] = ".";
        Assert.Throws<InvalidOperationException>(() => VerificationMailKeys.Load(configuration, settings));
    }

    [Theory]
    [InlineData("0", "3600")]
    [InlineData("3600", "1800")]
    [InlineData("3600", "604801")]
    public void InvalidSessionDurationsFailAtStartup(string idle, string lifetime)
    {
        using var configuration = new ConfigurationManager();
        configuration["Auth:IdleSeconds"] = idle;
        configuration["Auth:LifetimeSeconds"] = lifetime;
        Assert.Throws<InvalidOperationException>(() => AuthSettings.Load(configuration));
    }
}
