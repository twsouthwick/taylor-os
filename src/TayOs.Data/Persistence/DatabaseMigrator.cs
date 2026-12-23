using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace TayOs.Data;

/// <summary>
/// Brings the database schema up to date in <see cref="StartingAsync"/>, before any hosted service starts. It applies the
/// platform <see cref="TayOsDbContext"/> migrations, then each <see cref="IDatabaseMigration"/> in dependency order, under
/// one database migration lock so instances that start together take turns. A failure stops the host.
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
                var platform = services.GetRequiredService<IPlatformDatabaseMigration>();
                await using var platformContext = await platform.CreateContextAsync(cancellationToken);
                await ApplyAsync(platformContext, "platform", cancellationToken);
                var pluginMigrated = false;
                foreach (var contribution in contributions)
                {
                    logger.LogInformation("Applying database migrations for {Migration}.", contribution.Name);
                    await using var context = await contribution.CreateContextAsync(cancellationToken);
                    pluginMigrated |= await ApplyAsync(context, contribution.Name, cancellationToken);
                }

                if (pluginMigrated)
                {
                    await platform.OnPluginsMigratedAsync(platformContext, cancellationToken);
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

    private async Task<bool> ApplyAsync(DbContext context, string name, CancellationToken cancellationToken)
    {
        if (!context.Database.GetMigrations().Any())
        {
            return false;
        }

        var migrator = context.GetService<IMigrator>();
        var applied = false;
        foreach (var migration in await context.Database.GetPendingMigrationsAsync(cancellationToken))
        {
            logger.LogInformation("Applying {Context} migration {Migration}.", name, migration);
            await migrator.MigrateAsync(migration, cancellationToken);
            applied = true;
        }

        return applied;
    }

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

/// <summary>Supplies the platform <see cref="TayOsDbContext"/> for migrations.</summary>
internal interface IPlatformDatabaseMigration
{
    ValueTask<DbContext> CreateContextAsync(CancellationToken cancellationToken);
    Task OnPluginsMigratedAsync(DbContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Serializes migration runs across every instance that shares the database.</summary>
internal interface IDatabaseMigrationLock
{
    Task<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken);
}

internal static class DatabaseMigratorRegistration
{
    /// <summary>Registers <see cref="DatabaseMigrator"/> ahead of every other hosted service.</summary>
    internal static IServiceCollection AddDatabaseMigrator(this IServiceCollection services)
    {
        services.AddTaylorOsExecutionScopes();
        if (!services.Any(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(DatabaseMigrator)))
        {
            services.Insert(0, ServiceDescriptor.Singleton<IHostedService, DatabaseMigrator>());
        }

        return services;
    }
}
