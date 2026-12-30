using System.Text.Json;
using TayOs.Models;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class NewsGroupedDigestStoreTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset End = new(2026, 12, 18, 16, 0, 0, TimeSpan.Zero);

    [PostgresTheory]
    [InlineData("news.digest")]
    [InlineData("NewsDigest")]
    public async Task TheLatestCompletedDigestIsReadForItsOwnerAndAFailedRunDoesNotReplaceIt(string section)
    {
        // Arrange
        await using var host = await NewsPostgresHost.CreateAsync(postgres);
        var owner = await host.OpenAsync("reader");
        var other = await host.OpenAsync("other");
        var digest = new NewsGroupedDigest(End.AddDays(-1), End, "fixture", "v1",
            [new([new("Synthetic report.", ["a1"])], [new("a1", "https://news.example/a", "news.example", false, "hash", End.AddHours(-1))],
                false, 1, End.AddHours(-1))], false);
        await host.FinishDigestAsync(owner, "first", WorkItemStatus.Completed, new JobResult([], [], 1, 0).WithSection(section, digest));
        await host.FinishDigestAsync(owner, "second", WorkItemStatus.Failed, null);

        // Act
        var saved = await owner.News.GroupedDigest.ReadLatestAsync(default);

        // Assert
        Assert.Equal(JsonSerializer.Serialize(digest), JsonSerializer.Serialize(Assert.IsType<NewsGroupedDigest>(saved)));
        Assert.Null(await other.News.GroupedDigest.ReadLatestAsync(default));
    }

    [PostgresFact]
    public async Task DigestInputsAreTheOwnersEligibleArticlesInTheWindowNewestFirst()
    {
        // Arrange
        const string internalUrl = "https://internal.example/feed";
        await using var host = await NewsPostgresHost.CreateAsync(postgres);
        var owner = await host.OpenAsync("reader");
        var other = await host.OpenAsync("other");
        await AddAsync(owner, "start", End.AddDays(-1));
        await AddAsync(owner, "end", End);
        await AddAsync(owner, "duplicate", End.AddSeconds(-1), articleUrl: "https://news.example/end");
        await AddAsync(owner, "bad-url", End.AddSeconds(-2), articleUrl: "https://user:password@news.example/end");
        await AddAsync(owner, "blank", End.AddSeconds(-3), excerpt: " \t ");
        await AddAsync(owner, "signed-in", End.AddSeconds(-4), excerpt: "Signed-in excerpt.",
            articleText: "Private full text.", credentialOrigin: "https://news.example");
        await AddAsync(owner, "too-old", End.AddDays(-1).AddSeconds(-1));
        await AddAsync(owner, "future", End.AddSeconds(1));
        await AddAsync(owner, "private", End, isPrivate: true);
        await AddAsync(owner, "internal", End, feedUrl: internalUrl);
        await AddAsync(other, "another-owner", End);

        // Act
        var articles = await host.Store<INewsGroupedDigestStore>(owner).ReadInputsAsync(End.AddDays(-1), End, [internalUrl], 3, default);

        // Assert
        Assert.Equal(["https://news.example/end", "https://news.example/signed-in", "https://news.example/start"],
            articles.Select(article => article.Url.AbsoluteUri));
        // A signed-in article contributes only its feed excerpt, never the text read with the owner's credential.
        Assert.Equal(("Signed-in excerpt.", true), (articles[1].Text, articles[1].ExcerptOnly));

        async Task AddAsync(ITayOsUser user, string key, DateTimeOffset published, bool isPrivate = false,
            string? feedUrl = null, string? articleUrl = null, string excerpt = "Synthetic text.", string? articleText = null,
            string? credentialOrigin = null)
        {
            var feed = await host.FollowAsync(user, feedUrl ?? $"https://news.example/feed/{key}", key);
            await host.InsertEntryAsync(user, feed, new(key, articleUrl ?? $"https://news.example/{key}", excerpt, published, End,
                articleText is null ? null : ArticleAvailability.FullArticle, null, articleText, credentialOrigin, isPrivate));
        }
    }
}
