using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class NewsArticleRetentionTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task SavingAnArticleTrimsOnlyTheOldestFullTextForItsOwner()
    {
        await using var database = await postgres.CreateNewsMigratedAsync();
        var factory = database.CreateNewsContextFactory();
        var contexts = new OwnerContexts(factory);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 8, 0, 0, TimeSpan.Zero));
        var now = time.GetUtcNow();
        var users = new AppUserStore(factory, time);
        var reader = await users.ResolveAsync("https://login.example.test", "reader", null, default);
        var other = await users.ResolveAsync("https://login.example.test", "other", null, default);
        NewsSubscriptionStore subscriptions(Guid owner) => new(contexts.For(owner));
        const string feedUrl = "https://reader.example/feed";
        var feed = new ValidatedFeed(feedUrl, new("Fixture feed", null));
        Assert.Equal(1, await subscriptions(reader).InsertAsync([(feed, null)], default));
        Assert.Equal(1, await subscriptions(other).InsertAsync([(feed, null)], default));
        var readerFeed = Assert.Single(await subscriptions(reader).ListAsync()).Id;
        var otherFeed = Assert.Single(await subscriptions(other).ListAsync()).Id;

        var limit = NewsRefreshStore.RetainedArticlesPerOwner;
        await using var readerDb = contexts.CreateDbContext(reader);
        await using var otherDb = contexts.CreateDbContext(other);
        readerDb.NewsEntries.AddRange(Enumerable.Range(1, limit)
            .Select(index => StoredEntry(reader, readerFeed, $"old-{index}", now.AddMinutes(-index))));
        const string articleUrl = "https://reader.example/story";
        var pending = StoredEntry(reader, readerFeed, "pending", now);
        pending.ArticleText = null;
        pending.ArticleStatus = ArticleAvailability.FeedExcerptOnly;
        pending.Url = articleUrl;
        readerDb.NewsEntries.Add(pending);
        otherDb.NewsEntries.Add(StoredEntry(other, otherFeed, "other", now.AddYears(-1)));
        await readerDb.SaveChangesAsync();
        await otherDb.SaveChangesAsync();

        var changes = new OwnerChanges(time, Microsoft.Extensions.Logging.Abstractions.NullLogger<OwnerChanges>.Instance);
        var options = Options.Create(new JobRunnerOptions());
        var currentUser = new TestCurrentUser(reader);
        var jobSignals = new JobSignals();
        var jobCache = new ProtectedJobData(new EphemeralDataProtectionProvider());
        var queue = new PostgresJobQueue(new UserDbContextFactory(currentUser, contexts.Factory), currentUser, jobSignals, jobCache, changes, registrations: TestJobRegistrations.Platform);
        var systemScope = new CurrentUserScope();
        systemScope.MarkSystem();
        var systemJobs = new PostgresJobSystemStore(new SystemDbContextFactory(systemScope, factory), options, changes, jobSignals, jobCache);
        var enqueued = await queue.EnqueueAsync(
            new("refresh", "news", "Refresh news feeds", Kind: NewsJobKinds.RefreshNews), replaySafe: true, default);
        var job = Assert.IsType<JobSnapshot>(await systemJobs.ClaimAsync(default));
        Assert.Equal(enqueued.Id, job.Id);
        var jobStates = new PostgresJobStateStore(contexts.For(reader), jobCache);
        NewsRefreshStore store(Guid owner) => new(contexts.For(owner), time, changes, jobStates);
        var article = new SourceArticle(ArticleAvailability.FullArticle, "Fixture article",
            new("Publisher title", "New article text", null, null));
        await store(reader).SaveAsync(new(reader, job.Id, job.LeaseToken), job.ExecutionId, readerFeed,
            null, null, new Dictionary<string, SourceArticle> { ["pending"] = article },
            null, false, default);

        var entries = await readerDb.NewsEntries.AsNoTracking().ToDictionaryAsync(entry => entry.Key);
        Assert.Equal(limit + 1, entries.Count);
        Assert.Equal(limit, entries.Values.Count(entry => entry.ArticleText is not null));
        Assert.Equal("New article text", entries["pending"].ArticleText);
        Assert.Null(entries[$"old-{limit}"].ArticleText);
        Assert.Equal("Previously fetched text", await otherDb.NewsEntries.Select(entry => entry.ArticleText).SingleAsync());
    }

    [PostgresFact]
    public async Task UnchangedFeedReconsidersOnlyCachedArticlesAffectedByPublisherPolicy()
    {
        await using var database = await postgres.CreateNewsMigratedAsync();
        var factory = database.CreateNewsContextFactory();
        var contexts = new OwnerContexts(factory);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 8, 0, 0, TimeSpan.Zero));
        var owner = await new AppUserStore(factory, time).ResolveAsync("https://login.example.test", "reader", null, default);
        var subscriptions = new NewsSubscriptionStore(contexts.For(owner));
        var feed = new ValidatedFeed("https://reader.example/feed", new("Fixture feed", null));
        Assert.Equal(1, await subscriptions.InsertAsync([(feed, null)], default));
        var subscription = Assert.Single(await subscriptions.ListAsync()).Id;
        const string added = "https://added.example/story";
        const string unchanged = "https://unchanged.example/story";
        var now = time.GetUtcNow();
        var newlySupported = StoredEntry(owner, subscription, "new-policy", now);
        newlySupported.Url = added;
        var removed = StoredEntry(owner, subscription, "old-policy", now);
        removed.Url = "https://removed.example/story";
        removed.ArticleText = null;
        removed.ArticleStatus = ArticleAvailability.FeedExcerptOnly;
        removed.ArticleReason = NewsRefreshStore.PublisherExcerptReason;
        var stillSupported = StoredEntry(owner, subscription, "same-policy", now);
        stillSupported.Url = unchanged;
        stillSupported.ArticleText = null;
        stillSupported.ArticleStatus = ArticleAvailability.FeedExcerptOnly;
        stillSupported.ArticleReason = NewsRefreshStore.PublisherExcerptReason;
        var credentialed = StoredEntry(owner, subscription, "credentialed", now);
        credentialed.Url = "https://authorized.example/story";
        credentialed.ArticleCredentialOrigin = "https://authorized.example";
        await using var db = contexts.CreateDbContext(owner);
        db.NewsEntries.AddRange(newlySupported, removed, stillSupported, credentialed);
        await db.SaveChangesAsync();
        var changes = new OwnerChanges(time, Microsoft.Extensions.Logging.Abstractions.NullLogger<OwnerChanges>.Instance);
        var store = new NewsRefreshStore(contexts.For(owner), time, changes);

        var candidates = await store.ReadCandidatesAsync(subscription, null, url => url is added or unchanged, default);

        Assert.Equal(["new-policy", "old-policy"], candidates.Select(candidate => candidate.Key));
    }

    private static NewsEntry StoredEntry(Guid owner, Guid subscription, string key, DateTimeOffset firstSeen) => new()
    {
        OwnerId = owner, SubscriptionId = subscription, Key = key, ContentHash = "existing",
        Title = "Stored entry", FeedTitle = "Fixture", FirstSeenAtUtc = firstSeen,
        ArticleText = "Previously fetched text", ArticleStatus = ArticleAvailability.FullArticle
    };
}
