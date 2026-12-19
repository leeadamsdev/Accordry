using System.Text.Json;
using Accordry.Persistence.Authentication;
using Accordry.Persistence.Messaging;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Accordry.Persistence;

public sealed class AccordryDbContext(DbContextOptions<AccordryDbContext> options)
    : IdentityUserContext<Account, Guid>(options), IDataProtectionKeyContext
{
    public const string Schema = "accordry";

    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    // Stage the event alongside a database change, e.g. Identity's account creation.
    public void AddAuthenticationEvent(string action, string outcome, Guid? accountId)
    {
        Add(new AuthenticationEvent(Guid.CreateVersion7(), DateTimeOffset.UtcNow, action, outcome, accountId));
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.HasDefaultSchema(Schema);
        builder.Entity<Account>(account =>
        {
            account.ToTable("accounts");
            account.Property(user => user.Email).IsRequired();
            account.Property(user => user.NormalizedEmail).IsRequired();
            account.Property(user => user.UserName).IsRequired();
            account.Property(user => user.NormalizedUserName).IsRequired();
            account.HasIndex(user => user.NormalizedEmail).IsUnique().HasDatabaseName("ux_accounts_normalized_email");
            account.HasIndex(user => user.NormalizedUserName).HasDatabaseName("ux_accounts_normalized_user_name");
        });
        builder.Entity<IdentityUserClaim<Guid>>().ToTable("account_claims");
        builder.Entity<IdentityUserLogin<Guid>>().ToTable("account_logins");
        builder.Entity<IdentityUserToken<Guid>>().ToTable("account_tokens");
        builder.Entity<DataProtectionKey>().ToTable("data_protection_keys");
        OutboxEntry.Configure(builder);
        builder.Entity<PendingVerification>(entry =>
        {
            entry.ToTable("pending_verifications");
            entry.HasKey(item => item.AccountId);
            entry.Property(item => item.AccountId).ValueGeneratedNever();
            entry.HasOne<Account>().WithOne().HasForeignKey<PendingVerification>(item => item.AccountId);
            entry.HasIndex(item => item.DeliveryId).IsUnique();
        });
        builder.Entity<PendingPasswordReset>(entry =>
        {
            entry.ToTable("pending_password_resets");
            entry.HasKey(item => item.AccountId);
            entry.Property(item => item.AccountId).ValueGeneratedNever();
            entry.HasOne<Account>().WithOne().HasForeignKey<PendingPasswordReset>(item => item.AccountId);
            entry.HasIndex(item => item.DeliveryId).IsUnique();
        });
        builder.Entity<AuthenticationEvent>(entry =>
        {
            entry.ToTable("authentication_events");
            entry.Property(item => item.Id).ValueGeneratedNever();
            entry.Property(item => item.Action).HasMaxLength(48);
            entry.Property(item => item.Outcome).HasMaxLength(32);
        });

        foreach (IMutableEntityType entity in builder.Model.GetEntityTypes())
        {
            foreach (IMutableProperty property in entity.GetProperties())
            {
                property.SetColumnName(JsonNamingPolicy.SnakeCaseLower.ConvertName(property.Name));
            }
        }
    }
}
