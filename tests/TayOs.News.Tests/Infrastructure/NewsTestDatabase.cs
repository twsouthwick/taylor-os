using Bunit;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TayOs.Tests;

namespace TayOs.Tests.Infrastructure;

/// <summary>Test databases with the News module's and RSS provider's tables, as a host running <c>AddNews()</c> has.</summary>
internal static class NewsTestDatabase
{
    internal static ServiceCollection Registrations()
    {
        var services = new ServiceCollection();
        TestFeedSources.Register(services);
        return services;
    }

    internal static IReadOnlyList<IDbModelBuilderPlugin> Plugins()
    {
        using var services = Registrations().BuildServiceProvider();
        return [.. services.GetServices<IDbModelBuilderPlugin>()];
    }

    internal static async Task<PostgresTestDatabase> CreateNewsMigratedAsync(this PostgresFixture postgres)
    {
        var database = await postgres.CreateAppMigratedAsync();
        try
        {
            await PostgresTestDatabase.ApplyMigrationsAsync(database.CreateNewsContextFactory(), Registrations());
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    internal static IDbContextFactory<TayOsDbContext> CreateNewsContextFactory(this PostgresTestDatabase database,
        params IInterceptor[] interceptors) => database.CreateContextFactory(Plugins(), interceptors);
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

/// <summary>Registers the News pane's production inputs from the module, with the host's failure classification.</summary>
internal static class NewsPaneTestServices
{
    internal static void UseNewsUser(this BunitContext context, ITayOsUser user)
    {
        context.Services.AddCascadingValue(_ => user);
        context.Services.TryAddSingleton<TayOs.Components.Panes.IPaneFailures, TestPaneFailures>();
        context.Services.TryAddSingleton(_ => user.News.Subscriptions);
        context.Services.TryAddSingleton(_ => user.News.CredentialSettings);
        context.Services.TryAddSingleton(_ => user.News.Publishers);
        context.Services.TryAddSingleton(_ => user.News.SourceHelpers);
        context.Services.TryAddSingleton(_ => user.News.GroupedDigest);
        context.Services.TryAddSingleton(_ => user.News.Preferences);
        context.Services.TryAddSingleton(_ => user.Jobs);
    }

    private sealed class TestPaneFailures : TayOs.Components.Panes.IPaneFailures
    {
        public bool IsTransient(Exception exception) => TayOs.Data.TransientDatabaseFailure.IsTransient(exception);

        public bool IsSavedDataUnavailable(Exception exception) => exception is PersistenceAccessException
            || PersistenceAccessException.IsDatabaseAccessFailure(exception);
    }
}
