using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Accordry.Api.Authentication;
using Accordry.Api.IntegrationTests;
using Accordry.Migrator.Migrations;
using Accordry.Persistence.Authentication;
using Accordry.Persistence.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Accordry.Persistence.IntegrationTests.Authentication;

internal sealed class AuthReplicas(PostgresFixture postgres, RedisFixture redis,
    int idleSeconds = 1800, int lifetimeSeconds = 43200, DirectoryInfo? mailKeys = null, bool recoveryEnabled = false) : IAsyncDisposable
{
    private readonly string _tlsPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.pfx");
    private readonly bool _ownsMailKeys = mailKeys is null;
    private readonly List<ApiProcess> _processes = [];
    private readonly ConcurrentQueue<string> _logs = new();

    public Uri First => Addresses[0];
    public Uri Second => Addresses[1];
    public DirectoryInfo MailKeys { get; } = mailKeys ?? Directory.CreateTempSubdirectory();
    private Uri[] Addresses { get; set; } = [];

    public async Task StartAsync(CancellationToken token, bool registrationEnabled = true)
    {
        ApiProcess.CreateTestCertificate(_tlsPath);
        await using AccordryDbContext db = postgres.CreateContext();
        await DatabaseMigration.ApplyAsync(db, postgres.Keys, token);
        Dictionary<string, string> settings = CreateSettings(registrationEnabled, recoveryEnabled);
        _processes.Add(new ApiProcess(postgres.ApiConnectionString, settings, _logs.Enqueue));
        _processes.Add(new ApiProcess(postgres.ApiConnectionString, settings, _logs.Enqueue));
        Addresses = await Task.WhenAll(_processes.Select(api => GetAuthAddressAsync(api, token)));
        Assert.NotEqual(First, Second);
    }

    public async Task ReplaceFirstAsync(CancellationToken token, bool registrationEnabled = true, bool? enableRecovery = null)
    {
        ApiProcess original = _processes[0];
        _processes.RemoveAt(0);
        await original.DisposeAsync();
        Dictionary<string, string> settings = CreateSettings(registrationEnabled, enableRecovery ?? recoveryEnabled);
        var replacement = new ApiProcess(postgres.ApiConnectionString, settings, _logs.Enqueue);
        _processes.Insert(0, replacement);
        Addresses[0] = await GetAuthAddressAsync(replacement, token);
    }

    public HttpClient CreateClient()
    {
        using X509Certificate2 certificate = KeyProtection.LoadCertificate(_tlsPath);
        byte[] pin = certificate.RawData;
        return new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ServerCertificateCustomValidationCallback = (_, presented, _, errors) =>
                (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0
                && presented is not null && presented.RawDataMemory.Span.SequenceEqual(pin)
        });
    }

    public async Task<Credentials> CreateAccountAsync(bool confirmed = true)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AccordryDbContext>(options => options.UseNpgsql(postgres.ApiConnectionString));
        services.AddAccountIdentity();
        await using ServiceProvider provider = services.BuildServiceProvider(validateScopes: true);
        await using AsyncServiceScope scope = provider.CreateAsyncScope();
        UserManager<Account> users = scope.ServiceProvider.GetRequiredService<UserManager<Account>>();
        var credentials = Credentials.Generate();
        var account = new Account { UserName = Guid.NewGuid().ToString("N"), Email = credentials.Email, EmailConfirmed = confirmed };
        Assert.True((await users.CreateAsync(account, credentials.Password)).Succeeded);
        return credentials;
    }

    public void AssertLogsExclude(params string[] secrets)
    {
        Assert.NotEmpty(_logs);
        foreach (string secret in secrets)
        {
            Assert.False(_logs.Any(line => line.Contains(secret, StringComparison.OrdinalIgnoreCase)),
                "Sensitive information appeared in the API process log.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Task.WhenAll(_processes.Select(api => api.DisposeAsync().AsTask()));
        }
        finally
        {
            File.Delete(_tlsPath);
            if (_ownsMailKeys)
            {
                MailKeys.Delete(recursive: true);
            }
        }
    }

    private Dictionary<string, string> CreateSettings(bool registrationEnabled, bool enableRecovery)
    {
        Dictionary<string, string> settings = redis.ApiSettings(postgres.CertificatePath);
        settings["Auth__IdleSeconds"] = idleSeconds.ToString(CultureInfo.InvariantCulture);
        settings["Auth__LifetimeSeconds"] = lifetimeSeconds.ToString(CultureInfo.InvariantCulture);
        if (registrationEnabled)
        {
            settings["Auth__RegistrationEnabled"] = "true";
        }

        if (enableRecovery)
        {
            settings["Auth__PasswordRecoveryEnabled"] = "true";
        }

        if (registrationEnabled || enableRecovery)
        {
            settings["Email__KeyDirectory"] = MailKeys.FullName;
        }

        settings["Kestrel__Certificates__Default__Path"] = _tlsPath;
        return settings;
    }

    private static async Task<Uri> GetAuthAddressAsync(ApiProcess api, CancellationToken token)
    {
        Uri address = await api.GetAddressAsync(token);
        Assert.Equal(Uri.UriSchemeHttps, address.Scheme);
        return new Uri(address, "/api/v1/auth/");
    }
}

internal sealed record Credentials(string Email, string Password)
{
    public string LegacyHash(Account account)
    {
        var options = new PasswordHasherOptions();
        options.IterationCount /= 2;
        return new PasswordHasher<Account>(Options.Create(options)).HashPassword(account, Password);
    }

    public static Credentials Generate()
    {
        return new Credentials($"{Guid.NewGuid():N}@example.test", Convert.ToHexString(RandomNumberGenerator.GetBytes(16)));
    }
}
