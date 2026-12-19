using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace Accordry.Persistence.Messaging;

public sealed class VerificationEmail
{
    public required string Recipient { get; init; }
    public required string Token { get; init; }

    // The worker can open mail without ever receiving the API's authentication keys.
    public static IDataProtectionProvider CreateKeyRing(DirectoryInfo directory, bool readOnly)
    {
        return DataProtectionProvider.Create(directory, builder =>
        {
            builder.SetApplicationName("Accordry.Email");
            if (readOnly)
            {
                builder.DisableAutomaticKeyGeneration();
            }
        });
    }

    public void Enqueue(AccordryDbContext db, IDataProtectionProvider keys, Guid id, DateTimeOffset expiresAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Recipient);
        ArgumentException.ThrowIfNullOrWhiteSpace(Token);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Recipient.Length, 256);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Token.Length, 4096);
        byte[] encrypted = Protector(keys, id).Protect(JsonSerializer.SerializeToUtf8Bytes(this));
        new DeliveryOutbox(db).Enqueue(id, expiresAt, encrypted);
    }

    internal static VerificationEmail Open(IDataProtectionProvider keys, Guid id, byte[] encrypted)
    {
        byte[] bytes = Protector(keys, id).Unprotect(encrypted);
        return JsonSerializer.Deserialize<VerificationEmail>(bytes) ?? throw new JsonException();
    }

    private static IDataProtector Protector(IDataProtectionProvider keys, Guid id)
    {
        return keys.CreateProtector("Verification.v1", id.ToString("N"));
    }
}
