using TayOs.Models;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class NewsRefreshStoreTests(PostgresFixture postgres)
{
    private const string ExpiredExcerptReason =
        "The saved credentials for this source stopped working, so News shows the feed excerpt.";

    [PostgresFact]
    public async Task SavingARejectedArticleSignInReturnsThatPublishersSavedArticlesToTheExcerpt()
    {
        // Arrange
        const string origin = "https://publisher.example.test";
        await using var host = await NewsPostgresHost.CreateAsync(postgres);
        var owner = await host.OpenAsync("reader");
        var subscription = await host.FollowAsync(owner, "https://feeds.example.test/feed", "Fixture feed");
        Assert.NotNull(await owner.News.CredentialSettings.SaveAsync(subscription, NewsCredentialUse.Article, origin,
            new(NewsCredentialScheme.Bearer, null, "synthetic-fixture-grant"), default));
        var store = host.Store<INewsRefreshStore>(owner);
        var revision = Assert.IsType<NewsRefreshState>(await store.ReadAsync(subscription, default)).CredentialRevision;
        await host.InsertEntryAsync(owner, subscription, new("signed-in", $"{origin}/story", "Feed excerpt",
            ArticleStatus: ArticleAvailability.FullArticle, ArticleText: "Previously fetched text"));
        await host.InsertEntryAsync(owner, subscription, new("public", "https://other.example.test/story", "Feed excerpt",
            ArticleStatus: ArticleAvailability.FullArticle, ArticleText: "Previously fetched text"));
        var fence = await host.ClaimRefreshAsync(owner);
        var access = new NewsRefreshAccess(revision, FeedSignInRequired: false, FeedOrigin: null, ExpiredArticleOrigin: origin);

        // Act
        var outcome = await store.SaveAsync(fence, subscription,
            new(null, [], new Dictionary<string, SourceArticle>(), null, false, access), default);

        // Assert
        Assert.NotNull(outcome);
        Assert.Equal(new SavedArticle("signed-in", "Feed excerpt", null, (int)ArticleAvailability.FeedExcerptOnly,
            ExpiredExcerptReason), await host.ReadArticleAsync(owner, "signed-in"));
        Assert.Equal(new SavedArticle("public", "Feed excerpt", "Previously fetched text", (int)ArticleAvailability.FullArticle,
            null), await host.ReadArticleAsync(owner, "public"));
        Assert.Equal(NewsCredentialStatus.SignInRequired,
            Assert.Single(await owner.News.CredentialSettings.ListAsync(default)).Status);
    }
}
