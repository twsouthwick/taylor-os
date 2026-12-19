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
        var contexts = new OwnerScopedDbContextFactory(factory);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
        var store = new NewsPublisherStore(contexts, time);
        var sessions = new NewsPublisherSessionStore(contexts, new EphemeralDataProtectionProvider(), time);
        var subscriptions = new NewsSubscriptionStore(contexts, time);
        var entry = new NewsPublisherEntry("custom-one", "Custom News", Origin, Origin + "/login", ["https://id.example.test"]);
        NewsPublisherCookie[] cookies = [new("session", "synthetic-session-value", "custom.example.test", "/", null, true, true)];

        // A session for an owner-added publisher is saved only while the owner still lists it at that origin.
        Assert.False(await sessions.SaveAsync(alice, entry.Id, Origin, cookies, default, ownerAdded: true));
        Assert.Equal(NewsPublisherChange.Saved, await store.AddAsync(alice, entry, default));
        Assert.Equal(NewsPublisherChange.DuplicateOrigin, await store.AddAsync(alice, entry with { Id = "custom-two" }, default));
        Assert.Equal(NewsPublisherChange.Saved, await store.AddAsync(bob, entry, default));
        Assert.Equal(entry.NavigationOrigins, Assert.Single(await store.ListAsync(alice, default)).NavigationOrigins);
        Assert.False(await sessions.SaveAsync(alice, entry.Id, "https://other.example.test", cookies, default, ownerAdded: true));
        Assert.True(await sessions.SaveAsync(alice, entry.Id, Origin, cookies, default, ownerAdded: true));
        Assert.True(await sessions.SaveAsync(bob, entry.Id, Origin, cookies, default, ownerAdded: true));

        Assert.Equal(1, await subscriptions.InsertAsync(alice,
            [(new("https://feeds.example.test/fixture.xml", new("Fixture", null)), null)], default));
        var subscription = Assert.Single(await subscriptions.ListAsync(alice)).Id;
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
        Assert.Equal(NewsPublisherChange.Saved, await store.UpdateAsync(alice, entry with { Name = "Renamed" }, default));
        Assert.NotNull(await sessions.ReadForFetchAsync(alice, entry.Id, Origin, default));
        Assert.Equal(NewsPublisherChange.Missing, await store.UpdateAsync(bob, entry with { Id = "custom-two" }, default));
        Assert.False(await store.RemoveAsync(bob, "custom-two", default));

        Assert.True(await store.RemoveAsync(alice, entry.Id, default));

        Assert.Empty(await store.ListAsync(alice, default));
        Assert.Empty(await sessions.ListAsync(alice, default));
        Assert.Null(await sessions.ReadForFetchAsync(alice, entry.Id, Origin, default));
        await using (var db = contexts.CreateDbContext(alice))
        {
            var article = await db.NewsEntries.AsNoTracking().SingleAsync();
            Assert.Equal((ArticleAvailability.FeedExcerptOnly, NewsPublisherStore.RemovedReason, null, null, null),
                (article.ArticleStatus, article.ArticleReason, article.ArticleText, article.ArticlePublisherId, article.ArticleCredentialOrigin));
        }
        Assert.Equal(new("story", "Public excerpt.", "Feed excerpt only"),
            await subscriptions.ReadModelInputAsync(alice, subscription, "story", default));
        Assert.False(await sessions.SaveAsync(alice, entry.Id, Origin, cookies, default, ownerAdded: true));
        Assert.False(await store.RemoveAsync(alice, entry.Id, default));

        // Bob's copy and his session are untouched.
        Assert.Equal("Custom News", Assert.Single(await store.ListAsync(bob, default)).Name);
        Assert.NotNull(await sessions.ReadForFetchAsync(bob, entry.Id, Origin, default));
    }

    [PostgresFact]
    public async Task MovingAPublisherToAnotherOriginDeletesItsSessionAndTheListIsCapped()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var alice = await new AppUserStore(factory, new FakeTimeProvider()).ResolveAsync("https://login.example.test", "alice", null, default);
        var contexts = new OwnerScopedDbContextFactory(factory);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
        var store = new NewsPublisherStore(contexts, time);
        var sessions = new NewsPublisherSessionStore(contexts, new EphemeralDataProtectionProvider(), time);
        var entry = new NewsPublisherEntry("custom-one", "Custom News", Origin, Origin + "/login", []);
        Assert.Equal(NewsPublisherChange.Saved, await store.AddAsync(alice, entry, default));
        Assert.Equal(NewsPublisherChange.Saved, await store.AddAsync(alice,
            new("custom-two", "Second", "https://second.example.test", "https://second.example.test/login", []), default));
        Assert.True(await sessions.SaveAsync(alice, entry.Id, Origin,
            [new("session", "synthetic-session-value", "custom.example.test", "/", null, true, true)], default, ownerAdded: true));

        Assert.Equal(NewsPublisherChange.DuplicateOrigin,
            await store.UpdateAsync(alice, entry with { Origin = "https://second.example.test" }, default));
        Assert.Single(await sessions.ListAsync(alice, default));
        const string moved = "https://moved.example.test";
        Assert.Equal(NewsPublisherChange.Saved,
            await store.UpdateAsync(alice, entry with { Origin = moved, SignInUrl = moved + "/login" }, default));
        Assert.Empty(await sessions.ListAsync(alice, default));

        for (var i = 3; i <= NewsPublisherStore.MaxPublishers; i++)
        {
            Assert.Equal(NewsPublisherChange.Saved, await store.AddAsync(alice,
                new($"custom-{i}", $"Publisher {i}", $"https://p{i}.example.test", $"https://p{i}.example.test/login", []), default));
        }
        Assert.Equal(NewsPublisherChange.Limit, await store.AddAsync(alice,
            new("custom-extra", "Extra", "https://extra.example.test", "https://extra.example.test/login", []), default));
    }
}
