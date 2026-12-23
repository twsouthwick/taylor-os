using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace TayOs.Data;

internal static class PostgresDatabaseMigrations
{
    internal static IServiceCollection AddPostgresDatabaseMigrator(this IServiceCollection services)
    {
        services.TryAddSingleton<IDatabaseMigrationLock, PostgresDatabaseMigrationLock>();
        services.TryAddScoped<IPlatformDatabaseMigration, PostgresPlatformDatabaseMigration>();
        services.TryAddSingleton<IDatabaseProvider, PostgresDatabaseProvider>();
        services.AddPostgresPluginMigrations();
        return services.AddDatabaseMigrator();
    }
}

internal sealed class PostgresPlatformDatabaseMigration(IDbContextFactory<TayOsDbContext> contexts)
    : IPlatformDatabaseMigration
{
    public async ValueTask<DbContext> CreateContextAsync(CancellationToken cancellationToken) =>
        await contexts.CreateDbContextAsync(cancellationToken);

    public async Task OnPluginsMigratedAsync(DbContext context, CancellationToken cancellationToken)
    {
        // Plugins can install types such as vector after the runtime data source has cached the catalog.
        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        await context.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await connection.ReloadTypesAsync(cancellationToken);
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }
}

/// <summary>Gives plugin migrations contexts the platform's PostgreSQL connection.</summary>
internal sealed class PostgresDatabaseProvider(IDbContextFactory<TayOsDbContext> contexts, IServiceProvider services) : IDatabaseProvider
{
    public void Configure(DbContextOptionsBuilder options)
    {
        using var db = contexts.CreateDbContext();
        // The configured string keeps its credentials; an opened connection's string doesn't.
        options.UseTaylorOsPostgres(RelationalOptionsExtension.Extract(db.GetService<IDbContextOptions>()).ConnectionString);
    }

    public DbContext CreatePluginMigrationsContext<TPlugin>(TPlugin plugin) where TPlugin : IDbModelBuilderPlugin, new()
    {
        var factory = services.GetKeyedService<Func<DbContext>>(plugin.Name)
            ?? throw new InvalidOperationException($"No PostgreSQL migrations context is registered for '{plugin.Name}'.");
        return factory();
    }
}

internal sealed class PostgresDatabaseMigrationLock(IDbContextFactory<TayOsDbContext> contexts) : IDatabaseMigrationLock
{
    private const string LockKey = "pg_catalog.hashtextextended('taylor-os:database-migrator', 0)";

    public async Task<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken)
    {
        string? connectionString;
        await using (var db = await contexts.CreateDbContextAsync(cancellationToken))
        {
            // The configured string keeps its credentials; an opened connection's string doesn't.
            connectionString = RelationalOptionsExtension.Extract(db.GetService<IDbContextOptions>()).ConnectionString;
        }

        // A dedicated, unpooled session holds the lock so it can't take a pool slot the migrations need.
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            // Wait as long as another instance migrates; the startup token bounds the wait.
            await using var command = new NpgsqlCommand($"SELECT pg_catalog.pg_advisory_lock({LockKey})", connection) { CommandTimeout = 0 };
            await command.ExecuteNonQueryAsync(cancellationToken);
            return new Held(connection);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private sealed class Held(NpgsqlConnection connection) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var command = new NpgsqlCommand($"SELECT pg_catalog.pg_advisory_unlock({LockKey})", connection);
                await command.ExecuteNonQueryAsync();
            }
            finally
            {
                // Closing the session also releases the lock if the unlock above failed.
                await connection.DisposeAsync();
            }
        }
    }
}
