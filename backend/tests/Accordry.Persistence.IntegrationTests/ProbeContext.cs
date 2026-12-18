using Microsoft.EntityFrameworkCore;

namespace Accordry.Persistence.IntegrationTests;

// Keep the synthetic table entirely outside the application model and its migrations.
internal sealed class ProbeContext(string connectionString)
    : DbContext(new DbContextOptionsBuilder<ProbeContext>().UseNpgsql(connectionString).Options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Probe>().ToTable("restore_probe", "accordry");
    }
}

internal sealed class Probe
{
    public int Id { get; init; }
}
