using System.Net;
using System.Security.Cryptography;
using System.Xml.Linq;
using Accordry.Api.IntegrationTests;
using Accordry.Migrator.DataProtection;
using Accordry.Migrator.Migrations;
using Accordry.Persistence.IntegrationTests.DataProtection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

[assembly: HostingStartup(typeof(KeyRingProbe))]

namespace Accordry.Persistence.IntegrationTests.DataProtection;

public sealed class KeyRingTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData(" ", " ")]
    [InlineData("supplied.pfx", "local.pfx")]
    public void MigratorRequiresExactlyOneCertificateSource(string? supplied, string? local)
    {
        KeyRingConfigurationException error = Assert.Throws<KeyRingConfigurationException>(
            () => KeyRingBootstrap.FromConfiguration(supplied, local));
        Assert.Equal("Specify exactly one Data Protection certificate path.", error.Message);
    }

    [Fact]
    public async Task ReplicasShareEncryptedKeysAcrossReplacementAndRejectLossOfTheCertificate()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        CancellationToken token = timeout.Token;
        await using PostgresFixture fixture = await PostgresFixture.StartAsync(token);
        await using AccordryDbContext db = fixture.CreateContext();
        await DatabaseMigration.ApplyAsync(db, fixture.Keys, token);
        var settings = new Dictionary<string, string>
        {
            ["DataProtection__CertificatePath"] = fixture.CertificatePath,
            ["ASPNETCORE_HOSTINGSTARTUPASSEMBLIES"] = "Accordry.Persistence.IntegrationTests",
            ["DOTNET_ADDITIONAL_DEPS"] = Path.Combine(AppContext.BaseDirectory, "Accordry.Persistence.IntegrationTests.deps.json")
        };
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        Assert.Single(await db.DataProtectionKeys.ToListAsync(token));
        string payload = await ExchangeAsync(fixture, settings, client, token);

        await DatabaseMigration.ApplyAsync(db, fixture.Keys, token);
        await fixture.RestoreCopyAsync(token);
        var restored = new NpgsqlConnectionStringBuilder(fixture.ApiConnectionString) { Database = "restored" };
        await using var replacement = new ApiProcess(restored.ConnectionString, settings);
        await AssertCanReadAsync(client, await replacement.GetAddressAsync(token), payload, token);
        string? xml = await db.DataProtectionKeys.Select(key => key.Xml).SingleAsync(token);
        Assert.NotNull(xml);
        var key = XElement.Parse(xml);
        Assert.Contains(key.Descendants(), element => element.Name.LocalName == "CipherValue");
        Assert.DoesNotContain(key.Descendants(), element => element.Name.LocalName == "masterKey");

        File.Delete(fixture.CertificatePath);
        await Assert.ThrowsAsync<KeyRingConfigurationException>(() => DatabaseMigration.ApplyAsync(db, fixture.Keys, token));
        Assert.False(File.Exists(fixture.CertificatePath));
    }

    [Fact]
    public async Task ReplicasWaitForTheMigratorToCreateTheFirstKey()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        CancellationToken token = timeout.Token;
        await using PostgresFixture fixture = await PostgresFixture.StartAsync(token);
        await using AccordryDbContext db = fixture.CreateContext();
        await db.Database.MigrateAsync(token);
        Assert.Throws<KeyRingConfigurationException>(() => KeyRingBootstrap.FromConfiguration(fixture.CertificatePath, null));
        ApiProcess.CreateTestCertificate(fixture.CertificatePath);

        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        Dictionary<string, string> settings = redis.ApiSettings(fixture.CertificatePath);
        await using var replica = new ApiProcess(fixture.ApiConnectionString, settings);
        Uri endpoint = await replica.GetAddressAsync(token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        using HttpResponseMessage response = await client.GetAsync(new Uri(endpoint, "/health/ready"), token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.False(await db.DataProtectionKeys.AnyAsync(token));
    }

    [Fact]
    public async Task WrongCertificateBlocksMigrationAndReadinessWithoutReplacingKeys()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        CancellationToken token = timeout.Token;
        await using PostgresFixture fixture = await PostgresFixture.StartAsync(token);
        await using AccordryDbContext db = fixture.CreateContext();
        await DatabaseMigration.ApplyAsync(db, fixture.Keys, token);
        string? original = await db.DataProtectionKeys.Select(key => key.Xml).SingleAsync(token);
        File.Delete(fixture.CertificatePath);
        ApiProcess.CreateTestCertificate(fixture.CertificatePath);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => DatabaseMigration.ApplyAsync(db, fixture.Keys, token));

        await using RedisFixture redis = await RedisFixture.StartAsync(token);
        Dictionary<string, string> settings = redis.ApiSettings(fixture.CertificatePath);
        await using var replica = new ApiProcess(fixture.ApiConnectionString, settings);
        Uri endpoint = await replica.GetAddressAsync(token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        using HttpResponseMessage response = await client.GetAsync(new Uri(endpoint, "/health/ready"), token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(original, await db.DataProtectionKeys.Select(key => key.Xml).SingleAsync(token));
    }

    private static async Task<string> ExchangeAsync(PostgresFixture fixture, Dictionary<string, string> settings,
        HttpClient client, CancellationToken token)
    {
        await using var first = new ApiProcess(fixture.ApiConnectionString, settings);
        await using var second = new ApiProcess(fixture.ApiConnectionString, settings);
        Uri[] endpoints = await Task.WhenAll(first.GetAddressAsync(token), second.GetAddressAsync(token));
        string firstPayload = await client.GetStringAsync(new Uri(endpoints[0], "/protect"), token);
        string secondPayload = await client.GetStringAsync(new Uri(endpoints[1], "/protect"), token);
        await AssertCanReadAsync(client, endpoints[1], firstPayload, token);
        await AssertCanReadAsync(client, endpoints[0], secondPayload, token);
        return firstPayload;
    }

    private static async Task AssertCanReadAsync(HttpClient client, Uri endpoint, string payload, CancellationToken token)
    {
        using var content = new StringContent(payload);
        using HttpResponseMessage response = await client.PostAsync(new Uri(endpoint, "/unprotect"), content, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("shared", await response.Content.ReadAsStringAsync(token));
    }
}

// Loaded only into the child processes launched by this test, never shipped with the API.
internal sealed class KeyRingProbe : IHostingStartup, IStartupFilter
{
    public void Configure(IWebHostBuilder builder)
    {
        builder.ConfigureServices(services => services.AddSingleton<IStartupFilter>(this));
    }

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            IDataProtector protector = app.ApplicationServices.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector("Accordry.IntegrationTests");
            app.Map("/protect", branch => branch.Run(context =>
                context.Response.WriteAsync(protector.Protect("shared"), context.RequestAborted)));
            app.Map("/unprotect", branch => branch.Run(async context =>
            {
                using var reader = new StreamReader(context.Request.Body);
                string payload = await reader.ReadToEndAsync(context.RequestAborted);
                await context.Response.WriteAsync(protector.Unprotect(payload), context.RequestAborted);
            }));
            next(app);
        };
    }
}
