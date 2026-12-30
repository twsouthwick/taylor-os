using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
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
public sealed class NewsRefreshStoreTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task SavingARejectedArticleSignInReturnsThatPublishersSavedArticlesToTheExcerpt()
    {
        // Arrange
        const string origin = "https://publisher.example.test";
        await using var database = await postgres.CreateNewsMigratedAsync();
        var factory = database.CreateNewsContextFactory();
        var contexts = new OwnerContexts(factory);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 8, 0, 0, TimeSpan.Zero));
        var owner = await new AppUserStore(factory, time).ResolveAsync("https://login.example.test", "reader", null, default);
        var subscriptions = new NewsSubscriptionStore(contexts.User(owner).Data);
        Assert.Single(await subscriptions.InsertAsync(
            [new(new("https://feeds.example.test/feed", new("Fixture feed", null)), null)], default));
        var subscription = Assert.Single(await subscriptions.ListAsync([], default)).Id;
        var protection = new EphemeralDataProtectionProvider();
        Assert.True(await new NewsCredentialStore(contexts.User(owner), protection).SaveAsync(subscription, null,
            NewsCredentialUse.Article, origin, new(NewsCredentialScheme.Bearer, null, "synthetic-fixture-grant"), default));
        await using var db = contexts.CreateDbContext(owner);
        var revision = await db.NewsSubscriptions.Where(row => row.Id == subscription)
            .Select(row => row.CredentialRevision).SingleAsync();
        db.NewsEntries.AddRange(
            Entry(owner, subscription, "signed-in", $"{origin}/story"),
            Entry(owner, subscription, "public", "https://other.example.test/story"));
        await db.SaveChangesAsync();
        var changes = new OwnerChanges(time, NullLogger<OwnerChanges>.Instance);
        var jobSignals = new JobSignals();
        var jobCache = new ProtectedJobData(protection);
        var queue = new JobQueue(contexts.User(owner), jobSignals, jobCache, changes, registrations: TestJobRegistrations.Platform);
        await queue.EnqueueAsync(new("refresh", "news", "Refresh news feeds", Kind: NewsJobKinds.RefreshNews),
            replaySafe: true, default);
        var job = Assert.IsType<JobSnapshot>(await new JobSystemStore(new SystemDbContextFactory(factory),
            Options.Create(new JobRunnerOptions()), changes, jobSignals, jobCache).ClaimAsync(default));
        var store = new NewsRefreshStore(contexts.User(owner), contexts.User(owner).Data, time, changes,
            new UserJobStateStore(contexts.User(owner), jobCache));
        var access = new NewsRefreshAccess(revision, FeedSignInRequired: false, FeedOrigin: null, ExpiredArticleOrigin: origin);

        // Act
        var outcome = await store.SaveAsync(new(owner, job.Id, job.LeaseToken, job.ExecutionId), subscription,
            new(null, [], new Dictionary<string, SourceArticle>(), null, false, access), default);

        // Assert
        Assert.NotNull(outcome);
        var entries = await db.NewsEntries.AsNoTracking().ToDictionaryAsync(entry => entry.Key);
        Assert.Equal((null, ArticleAvailability.FeedExcerptOnly, NewsCredentialStore.ExpiredExcerptReason),
            (entries["signed-in"].ArticleText, entries["signed-in"].ArticleStatus, entries["signed-in"].ArticleReason));
        Assert.Equal(("Previously fetched text", ArticleAvailability.FullArticle),
            (entries["public"].ArticleText, entries["public"].ArticleStatus));
        Assert.Equal(NewsCredentialStatus.SignInRequired, await db.NewsCredentials.AsNoTracking()
            .Select(row => row.Status).SingleAsync());
    }

    private static NewsEntry Entry(Guid owner, Guid subscription, string key, string url) => new()
    {
        OwnerId = owner, SubscriptionId = subscription, Key = key, ContentHash = "existing", Url = url,
        Title = "Stored entry", FeedTitle = "Fixture", Excerpt = "Feed excerpt",
        FirstSeenAtUtc = new DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero),
        ArticleText = "Previously fetched text", ArticleStatus = ArticleAvailability.FullArticle
    };
}
