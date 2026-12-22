using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Data;
using TayOs.News;
using TayOs.Services;
using TayOs.Services.News;

namespace TayOs.Tests.Infrastructure;

/// <summary>
/// News data for host tests. The News module's tables and stores are internal to it, so these tests create its schema
/// through <c>AddNews()</c> and seed rows with SQL.
/// </summary>
internal static class NewsTestData
{
    internal static IServiceCollection Registrations()
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.TayOs.AddNews();
        return builder.Services;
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

    internal static IDbContextFactory<TayOsDbContext> CreateNewsContextFactory(this PostgresTestDatabase database)
    {
        using var services = Registrations().BuildServiceProvider();
        return database.CreateContextFactory(services.GetServices<IDbModelBuilderPlugin>());
    }

    internal static async Task<Guid> AddFeedAsync(IDbContextFactory<TayOsDbContext> factory, Guid owner, string feedUrl,
        string title)
    {
        var id = Guid.NewGuid();
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO news.subscriptions ("OwnerId", "Id", "FeedUrl", "Title", "IsPaused", "FeedSignInRequired",
                "CredentialRevision", "RefreshErrorIsTransient", "LastRefreshChangedEntries")
            VALUES ({owner}, {id}, {feedUrl}, {title}, FALSE, FALSE, {Guid.NewGuid()}, FALSE, 0)
            """);
        return id;
    }

    internal static async Task AddEntryAsync(IDbContextFactory<TayOsDbContext> factory, Guid owner, Guid feed, string key,
        string text, string url, DateTimeOffset firstSeen, bool privateFeed)
    {
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO news.entries ("OwnerId", "SubscriptionId", "Key", "ContentHash", "FeedTitle", "Title", "Url",
                "Excerpt", "FirstSeenAtUtc", "FromPrivateFeed")
            VALUES ({owner}, {feed}, {key}, {key}, 'Synthetic feed', {text}, {url}, {text}, {firstSeen}, {privateFeed})
            """);
    }
}

/// <summary>
/// Agent-readable feeds kept in memory per owner, for agent-run tests whose subject isn't News. The module's own tests
/// cover which saved entries it exposes.
/// </summary>
internal static class TestNewsFeeds
{
    private static readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, (NewsAgentFeed Feed, NewsAgentExcerpt[] Excerpts)>> Feeds = new();

    internal static Guid Add(Guid owner, string title, params NewsAgentExcerpt[] excerpts)
    {
        var id = Guid.NewGuid();
        Feeds.GetOrAdd(owner, _ => new())[id] = (new(id, title), excerpts);
        return id;
    }

    internal static IServiceCollection AddTestNewsFeeds(this IServiceCollection services) =>
        services.AddScoped<INewsAgentFeeds>(sp => new OwnerFeeds(sp.GetRequiredService<ICurrentUser>().User.Id));

    private sealed class OwnerFeeds(Guid owner) : INewsAgentFeeds
    {
        private IReadOnlyDictionary<Guid, (NewsAgentFeed Feed, NewsAgentExcerpt[] Excerpts)> Mine =>
            Feeds.TryGetValue(owner, out var feeds) ? feeds : new Dictionary<Guid, (NewsAgentFeed, NewsAgentExcerpt[])>();

        public Task<IReadOnlyList<NewsAgentFeed>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NewsAgentFeed>>([.. Mine.Values.Select(feed => feed.Feed).OrderBy(feed => feed.Title)]);

        public Task<Guid?> ReadRevisionAsync(Guid feed, CancellationToken ct) =>
            Task.FromResult<Guid?>(Mine.ContainsKey(feed) ? feed : null);

        public Task<IReadOnlyList<NewsAgentExcerpt>> ReadExcerptsAsync(Guid feed, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<NewsAgentExcerpt>>(Mine.TryGetValue(feed, out var found) ? [.. found.Excerpts.Take(limit)] : []);
    }
}
