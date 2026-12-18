using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection.KeyManagement;

namespace Accordry.Persistence.DataProtection;

// Fail before the default resolver can replace a key it cannot decrypt after a mismatched restore.
// Check every ring load, including the first successful read after a database outage.
internal sealed class VerifiedKeyManager(XmlKeyManager inner, bool allowEmptyRing) : IKeyManager
{
    public IReadOnlyCollection<IKey> GetAllKeys()
    {
        IReadOnlyCollection<IKey> keys = inner.GetAllKeys();
        if (!allowEmptyRing && keys.Count == 0)
        {
            throw new CryptographicException("The migrator must initialise the key ring first.");
        }

        foreach (IKey key in keys)
        {
            if (!key.IsRevoked && key.CreateEncryptor() is null)
            {
                throw new CryptographicException("Cannot decrypt a data protection key.");
            }
        }

        return keys;
    }

    public IKey CreateNewKey(DateTimeOffset activationDate, DateTimeOffset expirationDate)
    {
        return inner.CreateNewKey(activationDate, expirationDate);
    }

    public CancellationToken GetCacheExpirationToken()
    {
        return inner.GetCacheExpirationToken();
    }

    public void RevokeAllKeys(DateTimeOffset revocationDate, string? reason = null)
    {
        inner.RevokeAllKeys(revocationDate, reason);
    }

    public void RevokeKey(Guid keyId, string? reason = null)
    {
        inner.RevokeKey(keyId, reason);
    }
}
