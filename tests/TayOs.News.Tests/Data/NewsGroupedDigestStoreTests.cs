using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class NewsGroupedDigestStoreTests(PostgresFixture postgres)
{
    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DigestPersistsForItsOwnerAndAFailedRefreshDoesNotReplaceIt(bool legacy)
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var queue = test.Queue;
        var systemJobs = test.SystemJobs;
        var first = await queue.EnqueueAsync(Request("first"), replaySafe: true, default);
        Assert.Equal(first.Id, (await queue.EnqueueAsync(Request("duplicate"), replaySafe: true, default)).Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.EnqueueAsync(Request("mail") with { ConnectionAlias = "personal" }, replaySafe: true, default));

        var end = new DateTimeOffset(2026, 12, 18, 16, 0, 0, TimeSpan.Zero);
        var digest = new NewsGroupedDigest(end.AddDays(-1), end, "fixture", "v1",
            [new([new("Synthetic report.", ["a1"])], [new("a1", "https://news.example/a", "news.example", false, "hash", end.AddHours(-1))],
                false, 1, end.AddHours(-1))], false);
        var claim = Assert.IsType<JobSnapshot>(await systemJobs.ClaimAsync(default));
        Assert.Equal(first.Id, claim.Id);
        var result = new JobResult([], [], 1, 0);
        Assert.True(await systemJobs.FinishAsync(claim, WorkItemStatus.Completed, "Done.", null,
            legacy ? result.WithSection("NewsDigest", digest) : result.WithNewsDigest(digest), TimeSpan.Zero, default));
        await queue.EnqueueAsync(Request("second"), replaySafe: true, default);
        var second = Assert.IsType<JobSnapshot>(await systemJobs.ClaimAsync(default));
        Assert.True(await systemJobs.FinishAsync(second, WorkItemStatus.Failed, "Invalid citations.", "invalid_ai_output",
            null, TimeSpan.Zero, default));

        var saved = Assert.IsType<NewsGroupedDigest>(await test.NewsDigests(test.OwnerId).ReadLatestAsync(default));
        Assert.Equal(JsonSerializer.Serialize(digest), JsonSerializer.Serialize(saved));
        Assert.Null(await test.NewsDigests(test.OtherOwnerId).ReadLatestAsync(default));

        static TabWorkRequest Request(string id) => new(id, "news", "Refresh News digest", Kind: NewsJobKinds.DigestNews);
    }

    [PostgresFact]
    public async Task DigestOnlyReadsEligibleOwnerArticlesInItsWindow()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var end = new DateTimeOffset(2026, 12, 18, 16, 0, 0, TimeSpan.Zero);
        var internalUrl = "https://internal.example/feed";
        await using (var db = new OwnerContexts(test.Factory).CreateDbContext(test.OwnerId))
        {
            Add(db, test.OwnerId, "start", end.AddDays(-1));
            Add(db, test.OwnerId, "end", end);
            Add(db, test.OwnerId, "duplicate", end.AddSeconds(-1), articleUrl: "https://news.example/end");
            Add(db, test.OwnerId, "bad-url", end.AddSeconds(-2), articleUrl: "https://user:password@news.example/end");
            Add(db, test.OwnerId, "blank", end.AddSeconds(-3), excerpt: " \t ");
            Add(db, test.OwnerId, "signed-in", end.AddSeconds(-4), excerpt: "Signed-in excerpt.",
                articleText: "Private full text.", credentialOrigin: "https://news.example");
            Add(db, test.OwnerId, "too-old", end.AddDays(-1).AddSeconds(-1));
            Add(db, test.OwnerId, "future", end.AddSeconds(1));
            Add(db, test.OwnerId, "private", end, isPrivate: true);
            Add(db, test.OwnerId, "internal", end, feedUrl: internalUrl);
            await db.SaveChangesAsync();
        }
        await using (var db = new OwnerContexts(test.Factory).CreateDbContext(test.OtherOwnerId))
        {
            Add(db, test.OtherOwnerId, "another-owner", end);
            await db.SaveChangesAsync();
        }

        var articles = await test.NewsDigests(test.OwnerId).ReadInputsAsync(end.AddDays(-1), end, [internalUrl], 3, default);

        Assert.Equal(["https://news.example/end", "https://news.example/signed-in", "https://news.example/start"],
            articles.Select(article => article.Url.AbsoluteUri));
        // A signed-in article contributes only its feed excerpt, never the text read with the owner's credential.
        Assert.Equal(("Signed-in excerpt.", true), (articles[1].Text, articles[1].ExcerptOnly));

        void Add(TayOsDbContext db, Guid owner, string key, DateTimeOffset published, bool isPrivate = false,
            string? feedUrl = null, string? articleUrl = null, string excerpt = "Synthetic text.", string? articleText = null,
            string? credentialOrigin = null)
        {
            var feed = new NewsSubscription { OwnerId = owner, FeedUrl = feedUrl ?? $"https://news.example/feed/{key}", Title = key };
            db.NewsSubscriptions.Add(feed);
            db.NewsEntries.Add(new NewsEntry
            {
                OwnerId = owner, SubscriptionId = feed.Id, Key = key, ContentHash = "hash", Title = key, FeedTitle = key,
                Url = articleUrl ?? $"https://news.example/{key}", Excerpt = excerpt, FromPrivateFeed = isPrivate,
                FirstSeenAtUtc = end, PublishedAtUtc = published, ArticleText = articleText,
                ArticleStatus = articleText is null ? null : ArticleAvailability.FullArticle,
                ArticleCredentialOrigin = credentialOrigin
            });
        }
    }

    private sealed class JobTest(PostgresTestDatabase database) : IAsyncDisposable
    {
        private readonly JobSignals _signals = new();
        public ProtectedJobData JobData { get; } = new(new EphemeralDataProtectionProvider());
        public OwnerChanges Changes { get; } = new(new FakeTimeProvider(), NullLogger<OwnerChanges>.Instance);
        public Guid OwnerId { get; } = Guid.NewGuid();
        public Guid OtherOwnerId { get; } = Guid.NewGuid();
        public IDbContextFactory<TayOsDbContext> Factory { get; } = database.CreateNewsContextFactory();

        public JobQueue Queue
        {
            get
            {
                return new(new OwnerContexts(Factory).User(OwnerId), _signals, JobData, Changes,
                    registrations: TestJobRegistrations.Platform);
            }
        }

        public JobSystemStore SystemJobs
        {
            get
            {
                return new(new SystemDbContextFactory(Factory), Options.Create(new JobRunnerOptions { MaxConcurrency = 1 }),
                    Changes, _signals, JobData);
            }
        }

        public NewsGroupedDigestStore NewsDigests(Guid owner) =>
            new(new OwnerContexts(Factory).User(owner).Data, new UserJobStateStore(new OwnerContexts(Factory).User(owner), JobData));

        public static async Task<JobTest> CreateAsync(PostgresFixture postgres)
        {
            var test = new JobTest(await postgres.CreateNewsMigratedAsync());
            try
            {
                foreach (var owner in new[] { test.OwnerId, test.OtherOwnerId })
                {
                    await using var db = test.Factory.CreateDbContext();
                    db.SetOwner(owner);
                    db.Owners.Add(new OwnerRecord { Id = owner, CreatedAtUtc = DateTimeOffset.UtcNow });
                    await db.SaveChangesAsync();
                }
                return test;
            }
            catch
            {
                await test.DisposeAsync();
                throw;
            }
        }

        public ValueTask DisposeAsync() => database.DisposeAsync();
    }
}
