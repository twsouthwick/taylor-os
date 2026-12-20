using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Data;

/// <summary>A set of database migrations that <see cref="DatabaseMigrator"/> applies at startup after the platform schema.</summary>
public interface IDatabaseMigration
{
    /// <summary>A stable name that other contributions use in <see cref="DependsOn"/>.</summary>
    string Name { get; }

    /// <summary>Names of the contributions that must be migrated first. The platform schema is always migrated first.</summary>
    IReadOnlyCollection<string> DependsOn { get; }

    Task MigrateAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Brings the database schema up to date in <see cref="StartingAsync"/>, before any hosted service starts. It applies the
/// platform <see cref="TayOsDbContext"/> migrations, then each <see cref="IDatabaseMigration"/> in dependency order, under
/// one PostgreSQL advisory lock so instances that start together take turns. A failure stops the host.
/// </summary>
/// <remarks>Not a <c>BackgroundService</c>: its <c>ExecuteAsync</c> would run alongside the other services.</remarks>
internal sealed class DatabaseMigrator(IServiceScopeFactory scopes, ILogger<DatabaseMigrator> logger) : IHostedLifecycleService
{
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = await scopes.CreateSystemScopeAsync();
            var services = scope.ServiceProvider;
            var contributions = Order(services.GetServices<IDatabaseMigration>());
            await using (await services.GetRequiredService<IDatabaseMigrationLock>().AcquireAsync(cancellationToken))
            {
                await services.GetRequiredService<IPlatformDatabaseMigration>().MigrateAsync(cancellationToken);
                foreach (var contribution in contributions)
                {
                    logger.LogInformation("Applying database migrations for {Migration}.", contribution.Name);
                    await contribution.MigrateAsync(cancellationToken);
                }
            }

            logger.LogInformation("The database schema is current.");
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogCritical(exception, "Database migration failed. Taylor OS is stopping without running against the old schema.");
            throw;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Orders contributions so each runs after its dependencies, otherwise keeping registration order.</summary>
    internal static IReadOnlyList<IDatabaseMigration> Order(IEnumerable<IDatabaseMigration> migrations)
    {
        var registered = migrations.ToList();
        var byName = new Dictionary<string, IDatabaseMigration>(StringComparer.Ordinal);
        foreach (var migration in registered)
        {
            if (!byName.TryAdd(migration.Name, migration))
            {
                throw new InvalidOperationException($"More than one database migration is named '{migration.Name}'.");
            }
        }

        foreach (var migration in registered)
        {
            var missing = migration.DependsOn.FirstOrDefault(name => !byName.ContainsKey(name));
            if (missing is not null)
            {
                throw new InvalidOperationException(
                    $"Database migration '{migration.Name}' depends on '{missing}', which isn't registered.");
            }
        }

        var ordered = new List<IDatabaseMigration>(registered.Count);
        var done = new HashSet<string>(StringComparer.Ordinal);
        var path = new List<string>();
        foreach (var migration in registered)
        {
            Visit(migration);
        }

        return ordered;

        void Visit(IDatabaseMigration migration)
        {
            if (done.Contains(migration.Name))
            {
                return;
            }

            if (path.Contains(migration.Name))
            {
                var cycle = path.Skip(path.IndexOf(migration.Name)).Append(migration.Name);
                throw new InvalidOperationException($"Database migrations depend on each other in a cycle: {string.Join(" -> ", cycle)}.");
            }

            path.Add(migration.Name);
            foreach (var dependency in migration.DependsOn)
            {
                Visit(byName[dependency]);
            }

            path.RemoveAt(path.Count - 1);
            done.Add(migration.Name);
            ordered.Add(migration);
        }
    }
}

/// <summary>Applies the platform <see cref="TayOsDbContext"/> migrations.</summary>
internal interface IPlatformDatabaseMigration
{
    Task MigrateAsync(CancellationToken cancellationToken);
}

/// <summary>Serializes migration runs across every instance that shares the database.</summary>
internal interface IDatabaseMigrationLock
{
    Task<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken);
}

internal sealed class PlatformDatabaseMigration(IDbContextFactory<TayOsDbContext> contexts, ILogger<DatabaseMigrator> logger)
    : IPlatformDatabaseMigration
{
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var migrator = db.GetService<IMigrator>();
        foreach (var migration in await db.Database.GetPendingMigrationsAsync(cancellationToken))
        {
            logger.LogInformation("Applying platform migration {Migration}.", migration);
            await migrator.MigrateAsync(migration, cancellationToken);
        }
    }
}

internal sealed class PostgresDatabaseMigrationLock(IDbContextFactory<TayOsDbContext> contexts) : IDatabaseMigrationLock
{
    private const string LockKey = "pg_catalog.hashtextextended('taylor-os:database-migrator', 0)";
    private const string Lock = "SELECT pg_catalog.pg_advisory_lock(" + LockKey + ")";
    private const string Unlock = "SELECT pg_catalog.pg_advisory_unlock(" + LockKey + ")";

    public async Task<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken)
    {
        var db = await contexts.CreateDbContextAsync(cancellationToken);
        try
        {
            // A session lock on a connection held for the whole run, separate from the connections that migrate.
            await db.Database.OpenConnectionAsync(cancellationToken);
            await db.Database.ExecuteSqlRawAsync(Lock, cancellationToken);
            return new Held(db);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private sealed class Held(TayOsDbContext db) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await db.Database.ExecuteSqlRawAsync(Unlock);
            }
            finally
            {
                // Closing the session also releases the lock if the unlock above failed.
                await db.Database.CloseConnectionAsync();
                await db.DisposeAsync();
            }
        }
    }
}

internal static class DatabaseMigratorRegistration
{
    /// <summary>Registers <see cref="DatabaseMigrator"/> ahead of every other hosted service.</summary>
    internal static IServiceCollection AddDatabaseMigrator(this IServiceCollection services)
    {
        services.AddTaylorOsExecutionScopes();
        services.TryAddSingleton<IDatabaseMigrationLock, PostgresDatabaseMigrationLock>();
        services.TryAddScoped<IPlatformDatabaseMigration, PlatformDatabaseMigration>();
        if (!services.Any(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(DatabaseMigrator)))
        {
            services.Insert(0, ServiceDescriptor.Singleton<IHostedService, DatabaseMigrator>());
        }

        return services;
    }
}
