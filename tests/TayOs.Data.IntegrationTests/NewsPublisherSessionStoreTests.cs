using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using TayOs.Data;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class NewsPublisherSessionStoreTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task SessionsAreEncryptedOwnerScopedAndExpireFailClosed()
    {
        const string origin = "https://publisher.example.test";
        const string secret = "synthetic-session-value";
        const string excerpt = "Public feed excerpt.";
        const string fullText = "Synthetic subscribers-only article.";
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var users = new AppUserStore(factory, new FakeTimeProvider());
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var contexts = new OwnerScopedDbContextFactory(factory);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var sessions = new NewsPublisherSessionStore(contexts, new EphemeralDataProtectionProvider(), time);
        var subscriptions = new NewsSubscriptionStore(contexts);
        Assert.Equal(1, await subscriptions.InsertAsync(alice,
            [(new("https://feeds.example.test/fixture.xml", new("Fixture", null)), null)], default));
        var subscription = Assert.Single(await subscriptions.ListAsync(alice)).Id;
        NewsPublisherCookie[] cookies = [new("session", secret, "publisher.example.test", "/", time.GetUtcNow().AddDays(1), true, true)];

        Assert.False(await sessions.SaveAsync(alice, "fixture-news", origin,
            [new("other", secret, "elsewhere.example.test", "/", null, true, true)], default));
        Assert.True(await sessions.SaveAsync(alice, "fixture-news", origin, cookies, default));
        Assert.Empty(await sessions.ListAsync(bob, default));
        Assert.Null(await sessions.ReadForFetchAsync(bob, "fixture-news", origin, default));
        Assert.Null(await sessions.ReadForFetchAsync(alice, "fixture-news", "https://other.example.test", default));
        var fetch = Assert.IsType<NewsPublisherFetchSession>(await sessions.ReadForFetchAsync(alice, "fixture-news", origin, default));
        Assert.Equal(secret, Assert.Single(fetch.Cookies).Value);
        await using var db = contexts.CreateDbContext(alice);
        Assert.DoesNotContain(secret, Encoding.UTF8.GetString((await db.NewsPublisherSessions.AsNoTracking().SingleAsync()).ProtectedState!));

        db.NewsEntries.Add(new NewsEntry
        {
            OwnerId = alice, SubscriptionId = subscription, Key = "article", ContentHash = "article", FeedTitle = "Fixture",
            Title = "Fixture", Url = origin + "/story", Excerpt = excerpt, ArticleStatus = ArticleAvailability.FullArticle,
            ArticleText = fullText, ArticleCredentialOrigin = origin, ArticlePublisherId = "fixture-news"
        });
        await db.SaveChangesAsync();
        Assert.Equal(new("article", excerpt, "Feed excerpt only"), await subscriptions.ReadModelInputAsync(alice, subscription, "article", default));
        Assert.False(await sessions.SetConsentAsync(bob, "fixture-news", true, default));
        Assert.True(await sessions.SetConsentAsync(alice, "fixture-news", true, default));
        Assert.Equal(new("article", fullText, "Full article"), await subscriptions.ReadModelInputAsync(alice, subscription, "article", default));

        time.Advance(TimeSpan.FromDays(2));
        Assert.Empty(Assert.IsType<NewsPublisherFetchSession>(await sessions.ReadForFetchAsync(alice, "fixture-news", origin, default)).Cookies);
        Assert.False(await sessions.ExpireAsync(alice, "fixture-news", Guid.NewGuid(), default));
        Assert.False(await sessions.ExpireAsync(bob, "fixture-news", fetch.Revision, default));
        Assert.True(await sessions.ExpireAsync(alice, "fixture-news", fetch.Revision, default));

        var expired = await db.NewsPublisherSessions.AsNoTracking().SingleAsync();
        Assert.Equal((NewsCredentialStatus.SignInRequired, false), (expired.Status, expired.AllowRemoteArticleText));
        Assert.Null(expired.ProtectedState);
        var article = await db.NewsEntries.AsNoTracking().SingleAsync();
        Assert.Equal((ArticleAvailability.SignInRequired, NewsPublisherSessionStore.SignInReason, (string?)null),
            (article.ArticleStatus, article.ArticleReason, article.ArticleText));
        Assert.Equal(new("article", excerpt, "Feed excerpt only"), await subscriptions.ReadModelInputAsync(alice, subscription, "article", default));

        Assert.True(await sessions.SaveAsync(alice, "fixture-news", origin, cookies, default));
        Assert.Null((await db.NewsEntries.AsNoTracking().SingleAsync()).ArticleStatus);
        Assert.True(await sessions.SignOutAsync(alice, "fixture-news", default));
        Assert.Null(await sessions.ReadForFetchAsync(alice, "fixture-news", origin, default));
        Assert.Equal(NewsCredentialStatus.Revoked, Assert.Single(await sessions.ListAsync(alice, default)).Status);
    }
}
