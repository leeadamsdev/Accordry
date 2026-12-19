using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace Accordry.Persistence.Messaging;

public sealed class AccountEmail
{
    private AccountEmail(EmailKind kind, string recipient, string? token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recipient);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(recipient.Length, 256);
        if (kind != EmailKind.PasswordChanged)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(token);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(token.Length, 4096);
        }

        Kind = kind;
        Recipient = recipient;
        Token = token;
    }

    public EmailKind Kind { get; }
    public string Recipient { get; }
    public string? Token { get; }

    public static AccountEmail Verification(string recipient, string token)
    {
        return new AccountEmail(EmailKind.Verification, recipient, token);
    }

    public static AccountEmail PasswordReset(string recipient, string token)
    {
        return new AccountEmail(EmailKind.PasswordReset, recipient, token);
    }

    public static AccountEmail PasswordChanged(string recipient)
    {
        return new AccountEmail(EmailKind.PasswordChanged, recipient, null);
    }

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
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new Payload(Recipient, Token));
        byte[] encrypted = Protector(keys, id, Kind).Protect(payload);
        new DeliveryOutbox(db).Enqueue(id, expiresAt, encrypted, Kind);
    }

    internal static AccountEmail Open(IDataProtectionProvider keys, Guid id, byte[] encrypted, EmailKind kind)
    {
        byte[] bytes = Protector(keys, id, kind).Unprotect(encrypted);
        Payload payload = JsonSerializer.Deserialize<Payload>(bytes) ?? throw new JsonException();
        if (kind == EmailKind.PasswordChanged && payload.Token is not null)
        {
            throw new JsonException("A password change notice cannot carry a token.");
        }

        try
        {
            return new AccountEmail(kind, payload.Recipient, payload.Token);
        }
        catch (ArgumentException error)
        {
            throw new JsonException("Invalid account email.", error);
        }
    }

    private static IDataProtector Protector(IDataProtectionProvider keys, Guid id, EmailKind kind)
    {
        string purpose = kind switch
        {
            EmailKind.Verification => "Verification.v1",
            EmailKind.PasswordReset => "PasswordReset.v1",
            EmailKind.PasswordChanged => "PasswordChanged.v1",
            _ => throw new JsonException("Unknown account email kind.")
        };
        return keys.CreateProtector(purpose, id.ToString("N"));
    }

    // Preserve the original verification payload for messages queued during a rolling upgrade.
    private sealed record Payload(string Recipient, string? Token);
}
