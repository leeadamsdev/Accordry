using Microsoft.EntityFrameworkCore;

namespace Accordry.Persistence;

public sealed class AccordryDbContext(DbContextOptions<AccordryDbContext> options) : DbContext(options)
{
    public const string Schema = "accordry";

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);
    }
}
