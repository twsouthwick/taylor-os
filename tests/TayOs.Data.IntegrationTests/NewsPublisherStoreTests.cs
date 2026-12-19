using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class NewsPublisherStoreTests(PostgresFixture postgres)
{
    private const string Origin = "https://custom.example.test";

    [PostgresFact]
    public async Task PublishersAreOwnerScopedAndRemovingOneDeletesItsSessionAndReturnsArticlesToExcerpts()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var users = new AppUserStore(factory, new FakeTimeProvider());
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var contexts = new OwnerDatabase(factory);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
        NewsPublisherStore store(Guid owner) => new(contexts.For(owner), time);
        var protection = new EphemeralDataProtectionProvider();
        NewsPublisherSessionStore sessions(Guid owner) => new(contexts.For(owner), new TestCurrentUser(owner), protection, time);
        NewsSubscriptionStore subscriptions(Guid owner) => new(contexts.For(owner), time);
        var entry = new NewsPublisherEntry("custom-one", "Custom News", Origin, Origin + "/login", ["https://id.example.test"]);
        NewsPublisherCookie[] cookies = [new("session", "synthetic-session-value", "custom.example.test", "/", null, true, true)];

        // A session for an owner-added publisher is saved only while the owner still lists it at that origin.
        Assert.False(await sessions(alice).SaveAsync(entry.Id, Origin, cookies, default, ownerAdded: true));
        Assert.Equal(NewsPublisherChange.Saved, await store(alice).AddAsync(entry, default));
        Assert.Equal(NewsPublisherChange.DuplicateOrigin, await store(alice).AddAsync(entry with { Id = "custom-two" }, default));
        Assert.Equal(NewsPublisherChange.Saved, await store(bob).AddAsync(entry, default));
        Assert.Equal(entry.NavigationOrigins, Assert.Single(await store(alice).ListAsync(default)).NavigationOrigins);
        Assert.False(await sessions(alice).SaveAsync(entry.Id, "https://other.example.test", cookies, default, ownerAdded: true));
        Assert.True(await sessions(alice).SaveAsync(entry.Id, Origin, cookies, default, ownerAdded: true));
        Assert.True(await sessions(bob).SaveAsync(entry.Id, Origin, cookies, default, ownerAdded: true));

        Assert.Equal(1, await subscriptions(alice).InsertAsync(            [(new("https://feeds.example.test/fixture.xml", new("Fixture", null)), null)], default));
        var subscription = Assert.Single(await subscriptions(alice).ListAsync()).Id;
        await using (var db = contexts.CreateDbContext(alice))
        {
            db.NewsEntries.Add(new NewsEntry
            {
                OwnerId = alice, SubscriptionId = subscription, Key = "story", ContentHash = "story", FeedTitle = "Fixture",
                Title = "Fixture", Url = Origin + "/story", Excerpt = "Public excerpt.", ArticleStatus = ArticleAvailability.FullArticle,
                ArticleText = "Synthetic subscribers-only article.", ArticleCredentialOrigin = Origin, ArticlePublisherId = entry.Id
            });
            await db.SaveChangesAsync();
        }

        // Editing without moving the origin keeps the session; another owner can't edit or remove it.
        Assert.Equal(NewsPublisherChange.Saved, await store(alice).UpdateAsync(entry with { Name = "Renamed" }, default));
        Assert.NotNull(await sessions(alice).ReadForFetchAsync(entry.Id, Origin, default));
        Assert.Equal(NewsPublisherChange.Missing, await store(bob).UpdateAsync(entry with { Id = "custom-two" }, default));
        Assert.False(await store(bob).RemoveAsync("custom-two", default));

        Assert.True(await store(alice).RemoveAsync(entry.Id, default));

        Assert.Empty(await store(alice).ListAsync(default));
        Assert.Empty(await sessions(alice).ListAsync(default));
        Assert.Null(await sessions(alice).ReadForFetchAsync(entry.Id, Origin, default));
        await using (var db = contexts.CreateDbContext(alice))
        {
            var article = await db.NewsEntries.AsNoTracking().SingleAsync();
            Assert.Equal((ArticleAvailability.FeedExcerptOnly, NewsPublisherStore.RemovedReason, null, null, null),
                (article.ArticleStatus, article.ArticleReason, article.ArticleText, article.ArticlePublisherId, article.ArticleCredentialOrigin));
        }
        Assert.Equal(new("story", "Public excerpt.", "Feed excerpt only"),
            await subscriptions(alice).ReadModelInputAsync(subscription, "story", default));
        Assert.False(await sessions(alice).SaveAsync(entry.Id, Origin, cookies, default, ownerAdded: true));
        Assert.False(await store(alice).RemoveAsync(entry.Id, default));

        // Bob's copy and his session are untouched.
        Assert.Equal("Custom News", Assert.Single(await store(bob).ListAsync(default)).Name);
        Assert.NotNull(await sessions(bob).ReadForFetchAsync(entry.Id, Origin, default));
    }

    [PostgresFact]
    public async Task MovingAPublisherToAnotherOriginDeletesItsSessionAndTheListIsCapped()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var alice = await new AppUserStore(factory, new FakeTimeProvider()).ResolveAsync("https://login.example.test", "alice", null, default);
        var contexts = new OwnerDatabase(factory);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
        NewsPublisherStore store(Guid owner) => new(contexts.For(owner), time);
        var protection = new EphemeralDataProtectionProvider();
        NewsPublisherSessionStore sessions(Guid owner) => new(contexts.For(owner), new TestCurrentUser(owner), protection, time);
        var entry = new NewsPublisherEntry("custom-one", "Custom News", Origin, Origin + "/login", []);
        Assert.Equal(NewsPublisherChange.Saved, await store(alice).AddAsync(entry, default));
        Assert.Equal(NewsPublisherChange.Saved, await store(alice).AddAsync(            new("custom-two", "Second", "https://second.example.test", "https://second.example.test/login", []), default));
        Assert.True(await sessions(alice).SaveAsync(entry.Id, Origin,
            [new("session", "synthetic-session-value", "custom.example.test", "/", null, true, true)], default, ownerAdded: true));

        Assert.Equal(NewsPublisherChange.DuplicateOrigin,
            await store(alice).UpdateAsync(entry with { Origin = "https://second.example.test" }, default));
        Assert.Single(await sessions(alice).ListAsync(default));
        const string moved = "https://moved.example.test";
        Assert.Equal(NewsPublisherChange.Saved,
            await store(alice).UpdateAsync(entry with { Origin = moved, SignInUrl = moved + "/login" }, default));
        Assert.Empty(await sessions(alice).ListAsync(default));

        for (var i = 3; i <= NewsPublisherStore.MaxPublishers; i++)
        {
            Assert.Equal(NewsPublisherChange.Saved, await store(alice).AddAsync(                new($"custom-{i}", $"Publisher {i}", $"https://p{i}.example.test", $"https://p{i}.example.test/login", []), default));
        }
        Assert.Equal(NewsPublisherChange.Limit, await store(alice).AddAsync(            new("custom-extra", "Extra", "https://extra.example.test", "https://extra.example.test/login", []), default));
    }
}
