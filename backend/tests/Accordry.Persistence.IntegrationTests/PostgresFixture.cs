using System.Security.Cryptography;
using System.Text;
using Accordry.Migrator.DataProtection;
using Accordry.Migrator.Migrations;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Accordry.Persistence.IntegrationTests;

internal sealed class PostgresFixture : IAsyncDisposable
{
    private readonly PostgreSqlContainer _container;

    private PostgresFixture(PostgreSqlContainer container, string apiConnectionString, string migratorConnectionString)
    {
        _container = container;
        ApiConnectionString = apiConnectionString;
        MigratorConnectionString = migratorConnectionString;
    }

    public string ApiConnectionString { get; }

    public string MigratorConnectionString { get; }

    public string CertificatePath { get; } = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.pfx");

    public KeyRingBootstrap Keys => KeyRingBootstrap.FromConfiguration(null, CertificatePath);

    public static async Task<PostgresFixture> StartAsync(CancellationToken token)
    {
        string dockerfile = Path.Combine(AppContext.BaseDirectory, "postgres.Dockerfile");
        string firstLine = (await File.ReadAllLinesAsync(dockerfile, token))[0];
        if (!firstLine.StartsWith("FROM postgres:", StringComparison.Ordinal) ||
            !firstLine.Contains("@sha256:", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Expected a digest-pinned PostgreSQL base image.");
        }

        PostgreSqlContainer container = new PostgreSqlBuilder(firstLine["FROM ".Length..].Trim())
            .WithDatabase("postgres")
            .WithUsername("postgres")
            .WithPassword(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)))
            .WithResourceMapping(
                FilePath.Of(Path.Combine(AppContext.BaseDirectory, "provision.sh")),
                FilePath.Of("/docker-entrypoint-initdb.d/10-provision.sh"),
                fileMode: Unix.FileMode755)
            // The Testcontainers module disables these by default.
            .WithCommand("-c", "fsync=on", "-c", "full_page_writes=on", "-c", "synchronous_commit=on")
            .WithCreateParameterModifier(options =>
            {
                options.User = "postgres";
                (options.HostConfig?.PortBindings?["5432/tcp"]?.Single()
                    ?? throw new InvalidOperationException("Missing PostgreSQL test port.")).HostIP = "127.0.0.1";
            })
            .Build();

        try
        {
            await container.StartAsync(token);
            string api = await ReadConnectionStringAsync(container, "api", token);
            string migrator = await ReadConnectionStringAsync(container, "migrator", token);
            return new PostgresFixture(container, api, migrator);
        }
        catch
        {
            await container.DisposeAsync();
            throw;
        }
    }

    public async Task CreateSchemaAsAdministratorAsync(CancellationToken token)
    {
        var admin = new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
        {
            Host = "127.0.0.1",
            Database = "accordry",
            Pooling = false
        };
        await using var db = new ProbeContext(admin.ConnectionString);
        await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(token);
    }

    public AccordryDbContext CreateContext()
    {
        return new AccordryDbContext(new DbContextOptionsBuilder<AccordryDbContext>()
            .UseNpgsql(MigratorConnectionString).UseAsyncSeeding(RuntimePrivileges.ApplyAsync).Options);
    }

    public Task<string> GetWorkerConnectionStringAsync(CancellationToken token)
    {
        return ReadConnectionStringAsync(_container, "worker", token);
    }

    public async Task<string> RestoreCopyAsync(CancellationToken token)
    {
        const string archive = "/tmp/accordry.dump";
        await RunAsync(["pg_dump", "-U", "postgres", "-Fc", "-f", archive, "accordry"], token);
        await RunAsync(["createdb", "-U", "postgres", "-O", "accordry_migrator", "restored"], token);
        await RunAsync(["pg_restore", "-U", "postgres", "--exit-on-error", "-d", "restored", archive], token);
        return new NpgsqlConnectionStringBuilder(MigratorConnectionString) { Database = "restored" }.ConnectionString;
    }

    public Task StopAsync(CancellationToken token)
    {
        return _container.StopAsync(token);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _container.DisposeAsync();
        }
        finally
        {
            File.Delete(CertificatePath);
        }
    }

    private async Task RunAsync(string[] command, CancellationToken token)
    {
        ExecResult result = await _container.ExecAsync(command, token);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"{command[0]} exited with code {result.ExitCode}. {result.Stderr}");
        }
    }

    private static async Task<string> ReadConnectionStringAsync(PostgreSqlContainer container, string role, CancellationToken token)
    {
        byte[] password = await container.ReadFileAsync($"/tmp/accordry-{role}/password", token);
        return new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = container.GetMappedPublicPort(5432),
            Database = "accordry",
            Username = $"accordry_{role}",
            Password = Encoding.UTF8.GetString(password).Trim(),
            Pooling = false,
            Timeout = 5,
            CommandTimeout = 15
        }.ConnectionString;
    }
}
