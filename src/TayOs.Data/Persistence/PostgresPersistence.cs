using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Services;

namespace TayOs.Data;

internal static class PostgresPersistence
{
    internal static void AddTaylorOsPostgres(this IServiceCollection services, IConfiguration configuration, bool isDevelopment)
    {
        // Aspire provisions taylordb. Keep the raw factory for bootstrap and system paths, not for user operations.
        services.AddDbContextFactory<TayOsDbContext>(options =>
            options.UseNpgsql(configuration.GetConnectionString("taylordb"), npgsql => npgsql.UseVector()));
        services.RemoveAll<TayOsDbContext>(); // AddDbContextFactory also registers the context itself as scoped.
        services.AddScoped<IUserDbContextFactory, UserDbContextFactory>();
        services.AddPostgresDataProtection(configuration, isDevelopment);
        PostgresJobSystemStore.Register(services);
    }

    internal static async Task MigrateTaylorOsPostgresAsync(this IServiceProvider services)
    {
        // Startup migrations manage the shared schema before any owner can sign in.
        await using var scope = await services.GetRequiredService<IServiceScopeFactory>().CreateSystemScopeAsync();
        var scoped = scope.ServiceProvider;
        var contexts = scoped.GetRequiredService<IDbContextFactory<TayOsDbContext>>();
        await using var db = await contexts.CreateDbContextAsync();
        var logger = scoped.GetRequiredService<ILoggerFactory>().CreateLogger("TayOs.Database");
        await EnsureCreatedDatabaseUpgrader.MigrateAsync(db, logger,
            managedProtection: scoped.GetRequiredService<IDataProtectionProvider>());
    }
}

/// <summary>An owner-scoped context inside a transaction that holds the owner's row lock until it commits or is disposed.</summary>
internal sealed class OwnerLockedDbContext(TayOsDbContext db, IDbContextTransaction transaction) : IAsyncDisposable
{
    internal static async Task<OwnerLockedDbContext> OpenAsync(Task<TayOsDbContext> context, CancellationToken ct)
    {
        var db = await context;
        try
        {
            var transaction = await db.Database.BeginTransactionAsync(ct);
            try
            {
                await db.LockUserAsync(ct);
                return new OwnerLockedDbContext(db, transaction);
            }
            catch
            {
                await transaction.DisposeAsync();
                throw;
            }
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    public TayOsDbContext Db => db;

    public Task CommitAsync(CancellationToken ct) => transaction.CommitAsync(ct);

    public async ValueTask DisposeAsync()
    {
        await transaction.DisposeAsync();
        await db.DisposeAsync();
    }
}
