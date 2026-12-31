using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Data;

internal static class PostgresPluginMigrations
{
    internal static void AddPostgresPluginMigrations(this IServiceCollection services)
    {
        services.AddPostgresPluginMigrations<AgentsMigrationsDbContext>(AgentsMigrationsDbContext.PluginName);
        services.AddPostgresPluginMigrations<AiMigrationsDbContext>(AiMigrationsDbContext.PluginName);
        services.AddPostgresPluginMigrations<CalDavMigrationsDbContext>(CalDavMigrationsDbContext.PluginName);
        services.AddPostgresPluginMigrations<CalendarMigrationsDbContext>(CalendarMigrationsDbContext.PluginName);
        services.AddPostgresPluginMigrations<GitHubMigrationsDbContext>(GitHubMigrationsDbContext.PluginName);
        services.AddPostgresPluginMigrations<GoogleMigrationsDbContext>(GoogleMigrationsDbContext.PluginName);
        services.AddPostgresPluginMigrations<HomeAssistantMigrationsDbContext>(HomeAssistantMigrationsDbContext.PluginName);
        services.AddPostgresPluginMigrations<HomeMigrationsDbContext>(HomeMigrationsDbContext.PluginName);
        services.AddPostgresPluginMigrations<IcsMigrationsDbContext>(IcsMigrationsDbContext.PluginName);
        services.AddPostgresPluginMigrations<ImmichMigrationsDbContext>(ImmichMigrationsDbContext.PluginName);
        services.AddPostgresPluginMigrations<JellyfinMigrationsDbContext>(JellyfinMigrationsDbContext.PluginName);
        services.AddPostgresPluginMigrations<JobsMigrationsDbContext>(JobsMigrationsDbContext.PluginName);
        services.AddPostgresPluginMigrations<MailMigrationsDbContext>(MailMigrationsDbContext.PluginName);
        services.AddPostgresPluginMigrations<MicrosoftMigrationsDbContext>(MicrosoftMigrationsDbContext.PluginName);
        services.AddPostgresPluginMigrations<MountainsMigrationsDbContext>(MountainsMigrationsDbContext.PluginName);
        services.AddPostgresPluginMigrations<NewsMigrationsDbContext>(NewsMigrationsDbContext.PluginName);
        services.AddPostgresPluginMigrations<PhotosMigrationsDbContext>(PhotosMigrationsDbContext.PluginName);
        services.AddPostgresPluginMigrations<RssMigrationsDbContext>(RssMigrationsDbContext.PluginName);
        services.AddPostgresPluginMigrations<TasksMigrationsDbContext>(TasksMigrationsDbContext.PluginName);
        services.AddPostgresPluginMigrations<TestProviderMigrationsDbContext>(TestProviderMigrationsDbContext.PluginName);
        services.AddPostgresPluginMigrations<TodayMigrationsDbContext>(TodayMigrationsDbContext.PluginName);
        services.AddPostgresPluginMigrations<TrafficMigrationsDbContext>(TrafficMigrationsDbContext.PluginName);
        services.AddPostgresPluginMigrations<WeatherMigrationsDbContext>(WeatherMigrationsDbContext.PluginName);
    }

    internal static void AddPostgresPluginMigrations<TContext>(this IServiceCollection services, string name, string? migrationsAssembly = null)
        where TContext : PluginMigrationsDbContext
    {
        if (services.Any(descriptor => descriptor.ServiceType == typeof(IDbContextFactory<TContext>)))
        {
            return;
        }

        // EF tooling discovers these same factories through the startup host; the provider does not reference the modules.
        services.AddDbContextFactory<TContext>((services, options) =>
        {
            services.GetRequiredService<IDatabaseProvider>().Configure(options);
            if (migrationsAssembly is not null)
            {
                options.UseNpgsql(postgres => postgres.MigrationsAssembly(migrationsAssembly));
            }
        });
        services.TryAddKeyedSingleton<Func<DbContext>>(name, (services, _) =>
            services.GetRequiredService<IDbContextFactory<TContext>>().CreateDbContext);
    }

    // EF already caches a separate model per context type; using a plugin-set option would also create separate service providers.
    internal static IDbModelBuilderPlugin ModelPlugin(IEnumerable<IDbModelBuilderPlugin> plugins, string name) =>
        plugins.SingleOrDefault(plugin => plugin.Name == name)
        ?? throw new InvalidOperationException($"No database model plugin is registered for '{name}'.");
}

internal sealed class AgentsMigrationsDbContext(
    DbContextOptions<AgentsMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "agents";
}

internal sealed class AiMigrationsDbContext(
    DbContextOptions<AiMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "ai";
}

internal sealed class CalendarMigrationsDbContext(
    DbContextOptions<CalendarMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "calendar";
}

internal sealed class JobsMigrationsDbContext(
    DbContextOptions<JobsMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "jobs";
}

internal sealed class GitHubMigrationsDbContext(
    DbContextOptions<GitHubMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "github";
}

internal sealed class GoogleMigrationsDbContext(
    DbContextOptions<GoogleMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "google";
}

internal sealed class CalDavMigrationsDbContext(
    DbContextOptions<CalDavMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "caldav";
}

internal sealed class IcsMigrationsDbContext(
    DbContextOptions<IcsMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "ics";
}

internal sealed class HomeAssistantMigrationsDbContext(
    DbContextOptions<HomeAssistantMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "homeassistant";
}

internal sealed class HomeMigrationsDbContext(
    DbContextOptions<HomeMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "home";
}

internal sealed class ImmichMigrationsDbContext(
    DbContextOptions<ImmichMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "immich";
}

internal sealed class PhotosMigrationsDbContext(
    DbContextOptions<PhotosMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "photos";
}

internal sealed class JellyfinMigrationsDbContext(
    DbContextOptions<JellyfinMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "jellyfin";
}

internal sealed class MailMigrationsDbContext(
    DbContextOptions<MailMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "mail";
}

internal sealed class NewsMigrationsDbContext(
    DbContextOptions<NewsMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "news";
}

internal sealed class MicrosoftMigrationsDbContext(
    DbContextOptions<MicrosoftMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "microsoft";
}

internal sealed class RssMigrationsDbContext(
    DbContextOptions<RssMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "rss";
}

internal sealed class TasksMigrationsDbContext(
    DbContextOptions<TasksMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "tasks";
}

internal sealed class TestProviderMigrationsDbContext(
    DbContextOptions<TestProviderMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "test_provider";
}

internal sealed class TodayMigrationsDbContext(
    DbContextOptions<TodayMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "today";
}

internal sealed class WeatherMigrationsDbContext(
    DbContextOptions<WeatherMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "weather";
}

internal sealed class TrafficMigrationsDbContext(
    DbContextOptions<TrafficMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "traffic";
}

internal sealed class MountainsMigrationsDbContext(
    DbContextOptions<MountainsMigrationsDbContext> options, IEnumerable<IDbModelBuilderPlugin> plugins)
    : PluginMigrationsDbContext(options, PostgresPluginMigrations.ModelPlugin(plugins, PluginName))
{
    internal const string PluginName = "mountains";
}
