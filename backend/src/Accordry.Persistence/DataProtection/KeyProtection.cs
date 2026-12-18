using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;

namespace Accordry.Persistence.DataProtection;

public static class KeyProtection
{
    public static X509Certificate2 LoadCertificate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("DataProtection:CertificatePath is required.");
        }

        X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12FromFile(path, null, X509KeyStorageFlags.EphemeralKeySet);
        using RSA? key = certificate.GetRSAPrivateKey();
        DateTime now = DateTime.UtcNow;
        if (key is null || key.KeySize < 2048
            || now < certificate.NotBefore.ToUniversalTime() || now >= certificate.NotAfter.ToUniversalTime())
        {
            certificate.Dispose();
            throw new InvalidOperationException("Key protection needs a current certificate with an RSA private key of at least 2048 bits.");
        }

        return certificate;
    }

    public static void AddKeyProtection(this IServiceCollection services, X509Certificate2 certificate, bool allowEmptyRing = false)
    {
        services.AddDataProtection()
            .SetApplicationName("Accordry.Api")
            .PersistKeysToDbContext<AccordryDbContext>()
            .ProtectKeysWithCertificate(certificate)
            .UnprotectKeysWithAnyCertificate(certificate);
        services.AddSingleton<XmlKeyManager>();
        services.AddSingleton<IKeyManager>(provider =>
            new VerifiedKeyManager(provider.GetRequiredService<XmlKeyManager>(), allowEmptyRing));
    }
}
