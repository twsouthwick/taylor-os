using System.Text;
using System.Text.Json;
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
public sealed class NewsCredentialStoreTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task CredentialAndModelInputAreScopedAndRevocationDeletesTheSecret()
    {
        const string token = "synthetic-fixture-grant";
        const string origin = "https://publisher.example.test:8443";
        const string excerpt = "Public feed excerpt.";
        const string fullText = "Synthetic subscribers-only article.";
        await using var database = await postgres.CreateNewsMigratedAsync();
        var factory = database.CreateNewsContextFactory();
        var users = new AppUserStore(factory, new FakeTimeProvider());
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var contexts = new OwnerContexts(factory);
        var protection = new EphemeralDataProtectionProvider();
        NewsCredentialStore credentials(Guid owner) => new(contexts.User(owner), protection);
        NewsSubscriptionStore subscriptions(Guid owner) => new(contexts.User(owner).Data);

        var uri = new Uri("https://feeds.example.test/fixture.xml");
        Assert.Single(await subscriptions(alice).InsertAsync([new(new(uri.AbsoluteUri, new("Fixture", null)), null)], default));
        var subscription = Assert.Single(await subscriptions(alice).ListAsync([], default)).Id;
        var input = new NewsCredentialInput(NewsCredentialScheme.Bearer, null, token);
        Assert.True(await credentials(alice).SaveAsync(subscription, null, NewsCredentialUse.Article, origin, input, default));
        Assert.False(await credentials(bob).SaveAsync(subscription, null, NewsCredentialUse.Article, origin, input, default));
        Assert.False(await credentials(bob).SetConsentAsync(subscription, origin, true, default));
        Assert.Empty(await credentials(bob).ListAsync(default));
        Assert.DoesNotContain(token, JsonSerializer.Serialize(await credentials(alice).ListAsync(default)));

        await using var db = contexts.CreateDbContext(alice);
        var stored = await db.NewsCredentials.AsNoTracking().SingleAsync();
        Assert.DoesNotContain(token, Encoding.UTF8.GetString(stored.ProtectedCredential!));
        var time = new FakeTimeProvider();
        var changes = new OwnerChanges(time, Microsoft.Extensions.Logging.Abstractions.NullLogger<OwnerChanges>.Instance);
        var revision = Assert.IsType<NewsRefreshState>(await new NewsRefreshStore(contexts.User(alice), contexts.User(alice).Data, time, changes)
            .ReadAsync(subscription, default)).CredentialRevision;
        Assert.Equal(input, await credentials(alice).ReadForFetchAsync(subscription, revision, NewsCredentialUse.Article, origin, default));
        Assert.Null(await credentials(bob).ReadForFetchAsync(subscription, revision, NewsCredentialUse.Article, origin, default));
        Assert.Null(await credentials(alice).ReadForFetchAsync(subscription, revision, NewsCredentialUse.Feed, origin, default));
        Assert.Null(await credentials(alice).ReadForFetchAsync(subscription, revision, NewsCredentialUse.Article,
            "https://publisher.example.test", default));

        db.NewsEntries.AddRange(Entry("article", false), Entry("private", true));
        await db.SaveChangesAsync();
        Assert.Equal(new("article", excerpt, "Feed excerpt only"), await subscriptions(alice).ReadModelInputAsync(subscription, "article", default));
        Assert.Null(await subscriptions(bob).ReadModelInputAsync(subscription, "article", default));
        Assert.True(await credentials(alice).SetConsentAsync(subscription, origin, true, default));
        Assert.Equal(new("article", fullText, "Full article"), await subscriptions(alice).ReadModelInputAsync(subscription, "article", default));
        Assert.Null(await subscriptions(alice).ReadModelInputAsync(subscription, "private", default));
        Assert.True(await credentials(alice).SetConsentAsync(subscription, origin, false, default));
        Assert.Equal(new("article", excerpt, "Feed excerpt only"), await subscriptions(alice).ReadModelInputAsync(subscription, "article", default));

        Assert.False(await credentials(bob).RevokeAsync(subscription, NewsCredentialUse.Article, default));
        Assert.True(await credentials(alice).RevokeAsync(subscription, NewsCredentialUse.Article, default));
        Assert.Null((await db.NewsCredentials.AsNoTracking().SingleAsync()).ProtectedCredential);
        Assert.Null(await credentials(alice).ReadForFetchAsync(subscription, revision, NewsCredentialUse.Article, origin, default));
        var article = await db.NewsEntries.AsNoTracking().SingleAsync(row => row.Key == "article");
        Assert.Equal((ArticleAvailability.FeedExcerptOnly, NewsCredentialStore.RevokedExcerptReason),
            (article.ArticleStatus, article.ArticleReason));
        Assert.Null(article.ArticleText);
        Assert.Equal(excerpt, article.Excerpt);

        NewsEntry Entry(string key, bool privateFeed) => new()
        {
            OwnerId = alice, SubscriptionId = subscription, Key = key, ContentHash = key, FeedTitle = "Fixture", Title = "Fixture",
            Url = origin + "/story", Excerpt = excerpt, ArticleStatus = ArticleAvailability.FullArticle, ArticleText = fullText,
            ArticleCredentialOrigin = origin, FromPrivateFeed = privateFeed
        };
    }
}
