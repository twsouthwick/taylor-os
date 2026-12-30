using TayOs.Tests;

namespace TayOs.Tests.Infrastructure;

/// <summary>Test databases with the Agents module's tables, as a host running <c>AddAgents()</c> has.</summary>
internal static class AgentsTestDatabase
{
    internal static IServiceCollection Registrations()
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.TayOs.AddAgents();
        return builder.Services;
    }

    internal static IReadOnlyList<IDbModelBuilderPlugin> Plugins()
    {
        using var services = Registrations().BuildServiceProvider();
        return [.. services.GetServices<IDbModelBuilderPlugin>()];
    }

    internal static async Task<PostgresTestDatabase> CreateAgentsMigratedAsync(this PostgresFixture postgres)
    {
        var database = await postgres.CreateAppMigratedAsync();
        try
        {
            await PostgresTestDatabase.ApplyMigrationsAsync(database.CreateAgentsContextFactory(), Registrations());
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    internal static IDbContextFactory<TayOsDbContext> CreateAgentsContextFactory(this PostgresTestDatabase database) =>
        database.CreateContextFactory(Plugins());
}

/// <summary>A cache that always misses, for job hosts whose tests don't depend on caching.</summary>
internal sealed class PassThroughSharedCache : ISharedCache
{
    public ValueTask<T> GetOrCreateAsync<T>(CacheFeature feature, CacheScope scope, string identifier,
        Func<CancellationToken, ValueTask<T>> factory, TimeSpan? timeToLive = null, CancellationToken ct = default) => factory(ct);

    public ValueTask<T?> TryGetAsync<T>(CacheFeature feature, CacheScope scope, string identifier, CancellationToken ct = default)
        where T : class => ValueTask.FromResult<T?>(null);

    public ValueTask SetAsync<T>(CacheFeature feature, CacheScope scope, string identifier, T value,
        TimeSpan? timeToLive = null, CancellationToken ct = default) => ValueTask.CompletedTask;

    public ValueTask RemoveAsync(CacheFeature feature, CacheScope scope, string identifier, CancellationToken ct = default) =>
        ValueTask.CompletedTask;
}
