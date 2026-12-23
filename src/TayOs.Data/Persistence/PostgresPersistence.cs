using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Data;

internal static class PostgresPersistence
{
    extension(ITayOsBuilder tayOs)
    {
        internal ITayOsBuilder AddPostgres()
        {
            var builder = tayOs.Builder;
            if (builder.Services.Any(descriptor => descriptor.ServiceType == typeof(PostgresMarker)))
            {
                return tayOs;
            }

            builder.Services.TryAddSingleton<PostgresMarker>();
            builder.Services.AddTaylorOsPostgres(builder.Configuration, builder.Environment.IsDevelopment());
            builder.Services.AddDatabaseHealthCheck();
            builder.Services.AddDatabaseRetention();
            return tayOs.AddSystemDbContextFactory();
        }
    }

    internal static DbContextOptionsBuilder UseTaylorOsPostgres(this DbContextOptionsBuilder options, string? connectionString) =>
        options.UseNpgsql(connectionString, npgsql => npgsql.UseVector())
            .ReplaceService<IModelCustomizer, PostgresModelCustomizer>();

    internal static DbContextOptionsBuilder<TContext> UseTaylorOsPostgres<TContext>(
        this DbContextOptionsBuilder<TContext> options, string? connectionString) where TContext : DbContext
    {
        ((DbContextOptionsBuilder)options).UseTaylorOsPostgres(connectionString);
        return options;
    }

    internal static void AddTaylorOsPostgres(this IServiceCollection services, IConfiguration configuration, bool isDevelopment)
    {
        // Aspire provisions taylordb. Keep the raw factory for bootstrap and system paths, not for user operations.
        services.AddDbContextFactory<TayOsDbContext>((services, options) => options
            .UseTaylorOsPostgres(configuration.GetConnectionString("taylordb"))
            .UseModelPlugins(services.GetServices<IDbModelBuilderPlugin>()));
        services.RemoveAll<TayOsDbContext>(); // AddDbContextFactory also registers the context itself as scoped.
        services.TryAddScoped<IUserDbContextFactory, UserDbContextFactory>();
        services.AddPostgresModuleServices();
        services.AddPostgresDataProtection(configuration, isDevelopment);
        services.AddDatabaseMigrator();
    }

    internal static void AddPostgresModuleServices(this IServiceCollection services)
    {
        services.TryAddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        services.TryAddSingleton<IForeignKeyViolationDetector, PostgresForeignKeyViolationDetector>();
        services.TryAddSingleton<IDatabaseTextQueries, PostgresTextQueries>();
        services.TryAddSingleton<IDatabaseVectorQueries, PostgresVectorQueries>();
    }

    private sealed class PostgresMarker;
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
