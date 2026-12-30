using Bunit;
using Microsoft.Extensions.Hosting;
using TayOs.Components.Panes;
using TayOs.Provider.Rss;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TayOs.Tests;
using TayOs.Tests.Fakes;

namespace TayOs.Tests.Infrastructure;

/// <summary>Test databases with the News module's and RSS provider's tables, as a host running <c>AddNews()</c> has.</summary>
internal static class NewsTestDatabase
{
    /// <summary>A host with RSS, News and the user host, as composed in production.</summary>
    internal static HostApplicationBuilder Builder()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddRss().AddNews().AllowFakeProviders();
        builder.Services.AddTayOsUserHost();
        return builder;
    }

    internal static IServiceCollection Registrations() => Builder().Services;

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

/// <summary>Hands the News pane an opened user and the host's failure classification.</summary>
internal static class NewsPaneTestServices
{
    internal static void UseNewsUser(this BunitContext context, ITayOsUser user)
    {
        user.Features.Set<TayOs.Components.Panes.News.INewsDigestRuns>(new UnexpectedNewsDigestStart());
        context.Services.AddCardActionHandlerResolver().AddCascadingValue(_ => user);
        context.Services.TryAddSingleton<TayOs.Components.Panes.IPaneFailures, TestPaneFailures>();
    }

    private sealed class TestPaneFailures : TayOs.Components.Panes.IPaneFailures
    {
        public bool IsTransient(Exception exception) => TayOs.Data.TransientDatabaseFailure.IsTransient(exception);

        public bool IsSavedDataUnavailable(Exception exception) => exception is PersistenceAccessException
            || PersistenceAccessException.IsDatabaseAccessFailure(exception);
    }
}
