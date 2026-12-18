using Accordry.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Accordry.Migrator.Migrations;

internal sealed class DesignTimeFactory : IDesignTimeDbContextFactory<AccordryDbContext>
{
    public AccordryDbContext CreateDbContext(string[] args)
    {
        // Scaffolding and drift detection require only the provider model.
        var options = new DbContextOptionsBuilder<AccordryDbContext>();
        options.UseNpgsql();
        return new AccordryDbContext(options.Options);
    }
}
