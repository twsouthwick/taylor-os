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
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var users = new AppUserStore(factory, new FakeTimeProvider());
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var contexts = new OwnerScopedDbContextFactory(factory);
        var credentials = new NewsCredentialStore(contexts, new EphemeralDataProtectionProvider());
        var subscriptions = new NewsSubscriptionStore(contexts, TimeProvider.System);

        var uri = new Uri("https://feeds.example.test/fixture.xml");
        Assert.Equal(1, await subscriptions.InsertAsync(alice, [(new(uri.AbsoluteUri, new("Fixture", null)), null)], default));
        var subscription = Assert.Single(await subscriptions.ListAsync(alice)).Id;
        var input = new NewsCredentialInput(NewsCredentialScheme.Bearer, null, token);
        Assert.True(await credentials.SaveAsync(alice, subscription, null, NewsCredentialUse.Article, origin, input, default));
        Assert.False(await credentials.SaveAsync(bob, subscription, null, NewsCredentialUse.Article, origin, input, default));
        Assert.False(await credentials.SetConsentAsync(bob, subscription, origin, true, default));
        Assert.Empty(await credentials.ListAsync(bob, default));
        Assert.DoesNotContain(token, JsonSerializer.Serialize(await credentials.ListAsync(alice, default)));

        await using var db = contexts.CreateDbContext(alice);
        var stored = await db.NewsCredentials.AsNoTracking().SingleAsync();
        Assert.DoesNotContain(token, Encoding.UTF8.GetString(stored.ProtectedCredential!));
        var time = new FakeTimeProvider();
        var changes = new OwnerChanges(time, Microsoft.Extensions.Logging.Abstractions.NullLogger<OwnerChanges>.Instance);
        var revision = Assert.IsType<NewsRefreshState>(await new NewsRefreshStore(contexts, time, changes)
            .ReadAsync(alice, subscription, default)).CredentialRevision;
        Assert.Equal(input, await credentials.ReadForFetchAsync(alice, subscription, revision, NewsCredentialUse.Article, origin, default));
        Assert.Null(await credentials.ReadForFetchAsync(bob, subscription, revision, NewsCredentialUse.Article, origin, default));
        Assert.Null(await credentials.ReadForFetchAsync(alice, subscription, revision, NewsCredentialUse.Feed, origin, default));
        Assert.Null(await credentials.ReadForFetchAsync(alice, subscription, revision, NewsCredentialUse.Article,
            "https://publisher.example.test", default));

        db.NewsEntries.AddRange(Entry("article", false), Entry("private", true));
        await db.SaveChangesAsync();
        Assert.Equal(new("article", excerpt, "Feed excerpt only"), await subscriptions.ReadModelInputAsync(alice, subscription, "article", default));
        Assert.Null(await subscriptions.ReadModelInputAsync(bob, subscription, "article", default));
        Assert.True(await credentials.SetConsentAsync(alice, subscription, origin, true, default));
        Assert.Equal(new("article", fullText, "Full article"), await subscriptions.ReadModelInputAsync(alice, subscription, "article", default));
        Assert.Null(await subscriptions.ReadModelInputAsync(alice, subscription, "private", default));
        Assert.True(await credentials.SetConsentAsync(alice, subscription, origin, false, default));
        Assert.Equal(new("article", excerpt, "Feed excerpt only"), await subscriptions.ReadModelInputAsync(alice, subscription, "article", default));

        Assert.False(await credentials.RevokeAsync(bob, subscription, NewsCredentialUse.Article, default));
        Assert.True(await credentials.RevokeAsync(alice, subscription, NewsCredentialUse.Article, default));
        Assert.Null((await db.NewsCredentials.AsNoTracking().SingleAsync()).ProtectedCredential);
        Assert.Null(await credentials.ReadForFetchAsync(alice, subscription, revision, NewsCredentialUse.Article, origin, default));
        var article = await db.NewsEntries.AsNoTracking().SingleAsync(row => row.Key == "article");
        Assert.Equal(ArticleAvailability.SignInRequired, article.ArticleStatus);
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
