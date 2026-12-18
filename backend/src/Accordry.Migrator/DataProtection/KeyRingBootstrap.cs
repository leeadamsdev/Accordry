using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Accordry.Persistence;
using Accordry.Persistence.DataProtection;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Accordry.Migrator.DataProtection;

// Only fixed, operator-facing messages from this exception reach the migration log.
internal sealed class KeyRingConfigurationException(string message) : InvalidOperationException(message);

internal sealed class KeyRingBootstrap(string path, bool generateIfMissing)
{
    public static KeyRingBootstrap FromConfiguration(string? supplied, string? local)
    {
        if (string.IsNullOrWhiteSpace(supplied) == string.IsNullOrWhiteSpace(local))
        {
            throw new KeyRingConfigurationException("Specify exactly one Data Protection certificate path.");
        }

        if (!string.IsNullOrWhiteSpace(supplied))
        {
            return File.Exists(supplied)
                ? new KeyRingBootstrap(supplied, generateIfMissing: false)
                : throw new KeyRingConfigurationException("Missing Data Protection certificate.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(local);
        return new KeyRingBootstrap(local, generateIfMissing: true);
    }

    public async Task EnsureAsync(AccordryDbContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (generateIfMissing && !File.Exists(path))
        {
            if (await context.DataProtectionKeys.AnyAsync(token))
            {
                throw new KeyRingConfigurationException("Restore the certificate that protects the existing key ring.");
            }

            await GenerateAsync(path, token);
        }

        using X509Certificate2 certificate = KeyProtection.LoadCertificate(path);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AccordryDbContext>(options => options.UseNpgsql(context.Database.GetDbConnection()));
        services.AddKeyProtection(certificate, allowEmptyRing: true);
        await using ServiceProvider provider = services.BuildServiceProvider(validateScopes: true);

        // Materialise the first key under the migration lock before concurrent API startup.
        token.ThrowIfCancellationRequested();
        provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("Accordry.Bootstrap").Protect("ready");
    }

    private static async Task GenerateAsync(string path, CancellationToken token)
    {
        using var rsa = RSA.Create(3072);
        var request = new CertificateRequest("CN=Accordry local key protection", rsa,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(3));
        byte[] bytes = certificate.Export(X509ContentType.Pfx);
        string temporary = $"{path}.{Guid.NewGuid():N}";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            await using (var stream = new FileStream(temporary, options))
            {
                await stream.WriteAsync(bytes, token);
            }

            File.Move(temporary, path);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            File.Delete(temporary);
        }
    }
}
