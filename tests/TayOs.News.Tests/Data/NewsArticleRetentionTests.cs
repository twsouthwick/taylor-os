using TayOs.Models;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class NewsArticleRetentionTests(PostgresFixture postgres)
{
    private const int RetainedArticlesPerOwner = 100;
    private const string PublisherExcerptReason =
        "Taylor OS doesn't sign in to this publisher, so News shows the feed excerpt.";

    [PostgresFact]
    public async Task SavingAnArticleTrimsOnlyTheOldestFullTextForItsOwner()
    {
        // Arrange
        await using var host = await NewsPostgresHost.CreateAsync(postgres);
        var now = host.Time.GetUtcNow();
        var reader = await host.OpenAsync("reader");
        var other = await host.OpenAsync("other");
        var readerFeed = await host.FollowAsync(reader, "https://reader.example/feed", "Fixture feed");
        var otherFeed = await host.FollowAsync(other, "https://reader.example/feed", "Fixture feed");
        for (var index = 1; index <= RetainedArticlesPerOwner; index++)
        {
            await host.InsertEntryAsync(reader, readerFeed, Stored($"old-{index}", now.AddMinutes(-index)));
        }
        await host.InsertEntryAsync(reader, readerFeed, new("pending", "https://reader.example/story", FirstSeenAtUtc: now,
            ArticleStatus: ArticleAvailability.FeedExcerptOnly));
        await host.InsertEntryAsync(other, otherFeed, Stored("other", now.AddYears(-1)));
        var fence = await host.ClaimRefreshAsync(reader);
        var article = new SourceArticle(ArticleAvailability.FullArticle, "Fixture article",
            new("Publisher title", "New article text", null, null));

        // Act
        await host.Store<INewsRefreshStore>(reader).SaveAsync(fence, readerFeed,
            new(null, null, new Dictionary<string, SourceArticle> { ["pending"] = article }, null, false), default);

        // Assert
        var entries = (await host.ReadArticlesAsync(reader)).ToDictionary(entry => entry.Key);
        Assert.Equal(RetainedArticlesPerOwner + 1, entries.Count);
        Assert.Equal(RetainedArticlesPerOwner, entries.Values.Count(entry => entry.ArticleText is not null));
        Assert.Equal("New article text", entries["pending"].ArticleText);
        Assert.Null(entries[$"old-{RetainedArticlesPerOwner}"].ArticleText);
        Assert.Equal("Previously fetched text", (await host.ReadArticleAsync(other, "other")).ArticleText);
    }

    [PostgresFact]
    public async Task AnUnchangedFeedReconsidersOnlyCachedArticlesAffectedByPublisherPolicy()
    {
        // Arrange
        const string added = "https://added.example/story";
        const string unchanged = "https://unchanged.example/story";
        await using var host = await NewsPostgresHost.CreateAsync(postgres);
        var now = host.Time.GetUtcNow();
        var owner = await host.OpenAsync("reader");
        var subscription = await host.FollowAsync(owner, "https://reader.example/feed", "Fixture feed");
        await host.InsertEntryAsync(owner, subscription, Stored("new-policy", now) with { Url = added });
        await host.InsertEntryAsync(owner, subscription, Stored("old-policy", now) with
        {
            Url = "https://removed.example/story", ArticleText = null, ArticleStatus = ArticleAvailability.FeedExcerptOnly,
            ArticleReason = PublisherExcerptReason
        });
        await host.InsertEntryAsync(owner, subscription, Stored("same-policy", now) with
        {
            Url = unchanged, ArticleText = null, ArticleStatus = ArticleAvailability.FeedExcerptOnly,
            ArticleReason = PublisherExcerptReason
        });
        await host.InsertEntryAsync(owner, subscription, Stored("credentialed", now) with
        {
            Url = "https://authorized.example/story", CredentialOrigin = "https://authorized.example"
        });

        // Act
        var candidates = await host.Store<INewsRefreshStore>(owner)
            .ReadCandidatesAsync(subscription, null, url => url is added or unchanged, default);

        // Assert
        Assert.Equal(["new-policy", "old-policy"], candidates.Select(candidate => candidate.Key));
    }

    private static SavedEntry Stored(string key, DateTimeOffset firstSeen) => new(key, Excerpt: null,
        FirstSeenAtUtc: firstSeen, ArticleStatus: ArticleAvailability.FullArticle, ArticleText: "Previously fetched text");
}
