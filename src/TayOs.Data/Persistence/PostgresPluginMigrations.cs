using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Data;

internal static class PostgresPluginMigrations
{
    internal static void AddPostgresPluginMigrations(this IServiceCollection services)
    {
        services.AddPostgresPluginMigrations<AgentsMigrationsDbContext>("agents");
        services.AddPostgresPluginMigrations<AiMigrationsDbContext>("ai");
        services.AddPostgresPluginMigrations<CalendarMigrationsDbContext>("calendar");
        services.AddPostgresPluginMigrations<JobsMigrationsDbContext>("jobs");
        services.AddPostgresPluginMigrations<MailMigrationsDbContext>("mail");
        services.AddPostgresPluginMigrations<NewsMigrationsDbContext>("news");
        services.AddPostgresPluginMigrations<RssMigrationsDbContext>("rss");
        services.AddPostgresPluginMigrations<TodayMigrationsDbContext>("today");
        services.AddPostgresPluginMigrations<WeatherMigrationsDbContext>("weather");
    }

    internal static void AddPostgresPluginMigrations<TContext>(this IServiceCollection services, string name, string? migrationsAssembly = null)
        where TContext : PluginMigrationsDbContext
    {
        if (services.Any(descriptor => descriptor.ServiceType == typeof(IDbContextFactory<TContext>)))
        {
            return;
        }

        // EF tooling discovers these same factories through the startup host; Data does not reference the modules.
        services.AddDbContextFactory<TContext>((services, options) =>
        {
            services.GetRequiredService<IDatabaseProvider>().Configure(options);
            options.UseNpgsql(postgres => postgres.MigrationsAssembly(migrationsAssembly ?? typeof(TContext).Assembly.FullName));
            options.UseModelPlugins(services.GetServices<IDbModelBuilderPlugin>().Where(plugin => plugin.Name == name));
        });
        services.TryAddKeyedSingleton<Func<DbContext>>(name, (services, _) =>
            services.GetRequiredService<IDbContextFactory<TContext>>().CreateDbContext);
    }
}

internal sealed class AgentsMigrationsDbContext(DbContextOptions<AgentsMigrationsDbContext> options) : PluginMigrationsDbContext(options);
internal sealed class AiMigrationsDbContext(DbContextOptions<AiMigrationsDbContext> options) : PluginMigrationsDbContext(options);
internal sealed class CalendarMigrationsDbContext(DbContextOptions<CalendarMigrationsDbContext> options) : PluginMigrationsDbContext(options);
internal sealed class JobsMigrationsDbContext(DbContextOptions<JobsMigrationsDbContext> options) : PluginMigrationsDbContext(options);
internal sealed class MailMigrationsDbContext(DbContextOptions<MailMigrationsDbContext> options) : PluginMigrationsDbContext(options);
internal sealed class NewsMigrationsDbContext(DbContextOptions<NewsMigrationsDbContext> options) : PluginMigrationsDbContext(options);
internal sealed class RssMigrationsDbContext(DbContextOptions<RssMigrationsDbContext> options) : PluginMigrationsDbContext(options);
internal sealed class TodayMigrationsDbContext(DbContextOptions<TodayMigrationsDbContext> options) : PluginMigrationsDbContext(options);
internal sealed class WeatherMigrationsDbContext(DbContextOptions<WeatherMigrationsDbContext> options) : PluginMigrationsDbContext(options);
