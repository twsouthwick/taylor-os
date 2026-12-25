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
        string text, string? url, DateTimeOffset firstSeen, bool privateFeed)
    {
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO news.entries ("OwnerId", "SubscriptionId", "Key", "ContentHash", "FeedTitle", "Title", "Url",
                "Excerpt", "FirstSeenAtUtc", "FromPrivateFeed")
            VALUES ({owner}, {feed}, {key}, {key}, 'Synthetic feed', {text}, {url}, {text}, {firstSeen}, {privateFeed})
            """);
    }
}
