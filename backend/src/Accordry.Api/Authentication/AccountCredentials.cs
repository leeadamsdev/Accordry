using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using Accordry.Persistence;
using Accordry.Persistence.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Validation;
using Npgsql;

namespace Accordry.Api.Authentication;

[ValidatableType]
internal sealed class Credentials
{
    [Required, EmailAddress, MaxLength(256)]
    public required string Email
    {
        get;
        init => field = value?.Trim() ?? string.Empty;
    }

    [Required(AllowEmptyStrings = true), MaxLength(256)]
    public required string Password { get; init; }
}

internal sealed record AccountInfo(string Id, string Email);

// Match the normal password hashing cost even when no stored hash exists.
internal sealed class AbsentAccount(IPasswordHasher<Account> hasher)
{
    private readonly Account _account = new();
    private readonly string _hash = hasher.HashPassword(new Account(), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));

    public void Verify(string password)
    {
        hasher.VerifyHashedPassword(_account, _hash, password);
    }
}

internal sealed class AccountCredentials(UserManager<Account> manager, AccordryDbContext db, AbsentAccount absent,
    EmailVerification verification)
{
    public const int MinimumPasswordLength = 15;
    public const int MaximumPasswordLength = 128;

    public static bool IsValidPassword(string password)
    {
        return password.EnumerateRunes().Count() is >= MinimumPasswordLength and <= MaximumPasswordLength
            && !string.IsNullOrWhiteSpace(password);
    }

    public string NormaliseEmail(string email)
    {
        return manager.NormalizeEmail(email) ?? throw new InvalidOperationException("No email normaliser.");
    }

    public async Task RegisterAsync(string email, CancellationToken token)
    {
        var account = new Account { Id = Guid.CreateVersion7(), UserName = Guid.NewGuid().ToString("N"), Email = email };
        // Identity saves the new account and generates its security stamp before we can issue a link.
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        db.AddAuthenticationEvent("registration", "created", account.Id);
        try
        {
            IdentityResult result = await manager.CreateAsync(account);
            if (result.Succeeded)
            {
                verification.Queue(account);
                await db.SaveChangesAsync(token);
                await transaction.CommitAsync(token);
            }
            else if (result.Errors.Any(error => error.Code != nameof(IdentityErrorDescriber.DuplicateEmail)))
            {
                throw new InvalidOperationException("Account registration failed Identity validation.");
            }
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException
        { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "ux_accounts_normalized_email" })
        {
            // A concurrent registration won the race. Never overwrite its password or disclose the account.
        }
    }

    public async Task<Account?> AuthenticateAsync(Credentials input)
    {
        Account? account = await manager.FindByEmailAsync(input.Email);
        // Identity can rehash a matching legacy password and rotate the stamp on a rejected login.
        if (account is not { EmailConfirmed: true, PasswordHash: not null })
        {
            absent.Verify(input.Password);
            return null;
        }

        bool matches = await manager.CheckPasswordAsync(account, input.Password);
        return matches && account.DisabledAt is null && account.SecurityStamp is not null
            && !account.TwoFactorEnabled && !await manager.IsLockedOutAsync(account) ? account : null;
    }
}
