using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace TayOs.Data;

internal static class PostgresPersistence
{
    internal static void AddTaylorOsPostgres(this IServiceCollection services, IConfiguration configuration, bool isDevelopment)
    {
        // Aspire provisions taylordb. A factory lets the singleton stores open a context per operation.
        services.AddDbContextFactory<TayOsDbContext>(options =>
            options.UseNpgsql(configuration.GetConnectionString("taylordb"), npgsql => npgsql.UseVector()));
        services.AddSingleton<OwnerScopedDbContextFactory>();
        services.AddPostgresDataProtection(configuration, isDevelopment);
    }

    internal static async Task MigrateTaylorOsPostgresAsync(this IServiceProvider services)
    {
        await using var scope = await services.GetRequiredService<IServiceScopeFactory>().CreateSystemScopeAsync();
        var scoped = scope.ServiceProvider;
        var contexts = scoped.GetRequiredService<IDbContextFactory<TayOsDbContext>>();
        await using var db = await contexts.CreateDbContextAsync();
        var logger = scoped.GetRequiredService<ILoggerFactory>().CreateLogger("TayOs.Database");
        await EnsureCreatedDatabaseUpgrader.MigrateAsync(db, logger,
            managedProtection: scoped.GetRequiredService<IDataProtectionProvider>());
    }
}
