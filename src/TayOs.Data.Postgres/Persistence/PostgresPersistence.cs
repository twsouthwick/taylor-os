using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Data;

public static class PostgresPersistence
{
    extension(ITayOsBuilder tayOs)
    {
        public ITayOsBuilder AddPostgres()
        {
            var builder = tayOs.Builder;
            if (builder.Services.Any(descriptor => descriptor.ServiceType == typeof(PostgresMarker)))
            {
                return tayOs;
            }

            builder.Services.TryAddSingleton<PostgresMarker>();
            builder.Services.AddTaylorOsPostgres(builder.Configuration, builder.Environment.IsDevelopment());
            builder.Services.AddPostgresHealthCheck(builder.Configuration);
            builder.Services.AddDatabaseRetention();
            return tayOs.AddSystemDbContextFactory();
        }
    }

    internal static DbContextOptionsBuilder UseTaylorOsPostgres(this DbContextOptionsBuilder options, string? connectionString) =>
        options.UseNpgsql(connectionString, npgsql => npgsql
                .UseVector().MigrationsAssembly(typeof(PostgresPersistence).Assembly.GetName().Name))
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
        services.TryAddSingleton<IPlatformDatabaseOperations>(PostgresPlatformOperations.Instance);
        services.AddDbContextFactory<TayOsDbContext>((services, options) => options
            .UseTaylorOsPostgres(configuration.GetConnectionString("taylordb"))
            .UseModelPlugins(services.GetServices<IDbModelBuilderPlugin>()));
        services.RemoveAll<TayOsDbContext>(); // AddDbContextFactory also registers the context itself as scoped.
        services.TryAddScoped<IUserDbContextFactory, UserDbContextFactory>();
        services.AddPostgresModuleServices();
        services.AddDatabaseDataProtection(configuration, isDevelopment);
        services.AddPostgresDatabaseMigrator();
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
