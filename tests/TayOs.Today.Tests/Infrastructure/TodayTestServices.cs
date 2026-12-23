using Microsoft.AspNetCore.DataProtection;

namespace TayOs.Tests.Infrastructure;

/// <summary>The durable job queue over a test database, with the Today module added as a host running <c>AddToday()</c> has it.</summary>
internal static class TodayTestServices
{
    internal static void AddQueueServices(IServiceCollection services, IDbContextFactory<TayOsDbContext> factory)
    {
        Compose(services, tayOs => tayOs.AddSystemDbContextFactory().AddJobs());
        services.AddLogging();
        services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        services.AddSingleton<ISharedCache, PassThroughSharedCache>();
        services.AddSingleton(factory);
        services.AddSingleton<OwnerContexts>();
        services.AddScoped<IUserDbContextFactory, UserDbContextFactory>();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton(new ProtectedCache(new EphemeralDataProtectionProvider()));
        services.TryAddSingleton(TimeProvider.System);
        services.AddOwnerChanges();
        services.AddTaylorOsExecutionScopes();
        services.AddJobTestUser();
        services.AddOptions<JobRunnerOptions>();
    }

    internal static void AddToday(IServiceCollection services) => Compose(services, tayOs => tayOs.AddToday());

    internal static Task<Guid> CreateOwnerAsync(IDbContextFactory<TayOsDbContext> factory, string name) =>
        new AppUserStore(factory, TimeProvider.System).ResolveAsync("https://login.example.test", name, null, default);

    private static void Compose(IServiceCollection services, Action<ITayOsBuilder> add)
    {
        var host = Host.CreateEmptyApplicationBuilder(null);
        foreach (var descriptor in services.ToArray())
            host.Services.Add(descriptor);
        add(host.TayOs);
        services.Clear();
        foreach (var descriptor in host.Services)
            services.Add(descriptor);
    }

    /// <summary>A cache that always misses; the schedule doesn't depend on caching.</summary>
    private sealed class PassThroughSharedCache : ISharedCache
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
}
