using System.Text;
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
        var contexts = new OwnerDatabase(factory);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var sessions = new NewsPublisherSessionStore(contexts, new EphemeralDataProtectionProvider(), time);
        var subscriptions = new NewsSubscriptionStore(contexts, time);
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
        // Every cookie has expired: dispatch uses the excerpt even before any refresh expires the session.
        Assert.Equal(new("article", excerpt, "Feed excerpt only"), await subscriptions.ReadModelInputAsync(alice, subscription, "article", default));
        Assert.Equal(new NewsPublisherSessionView("fixture-news", origin, NewsCredentialStatus.SignInRequired, false),
            Assert.Single(await sessions.ListAsync(alice, default)));
        Assert.Equal(0, await sessions.ExpireDueAsync(bob, default));
        Assert.Equal(1, await sessions.ExpireDueAsync(alice, default));
        Assert.Equal(0, await sessions.ExpireDueAsync(alice, default));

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

    [PostgresFact]
    public async Task RefreshResultsAreFencedBySessionAndExpireInTheSameSave()
    {
        const string publisher = "fixture-news";
        const string origin = "https://publisher.example.test";
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var alice = await new AppUserStore(factory, new FakeTimeProvider()).ResolveAsync("https://login.example.test", "alice", null, default);
        var contexts = new OwnerDatabase(factory);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var sessions = new NewsPublisherSessionStore(contexts, new EphemeralDataProtectionProvider(), time);
        var subscriptions = new NewsSubscriptionStore(contexts, time);
        var changes = new OwnerChanges(time, Microsoft.Extensions.Logging.Abstractions.NullLogger<OwnerChanges>.Instance);
        var refresh = new NewsRefreshStore(contexts, time, changes);
        Assert.Equal(1, await subscriptions.InsertAsync(alice,
            [(new("https://feeds.example.test/fixture.xml", new("Fixture", null)), null)], default));
        var subscription = Assert.Single(await subscriptions.ListAsync(alice)).Id;
        await using var db = contexts.CreateDbContext(alice);
        db.NewsEntries.Add(new NewsEntry
        {
            OwnerId = alice, SubscriptionId = subscription, Key = "story", ContentHash = "story", FeedTitle = "Fixture",
            Title = "Fixture", Url = origin + "/story", Excerpt = "Excerpt.", ArticleStatus = ArticleAvailability.FeedExcerptOnly,
            ArticleReason = "Read without a session."
        });
        await db.SaveChangesAsync();
        NewsPublisherCookie[] cookies = [new("session", "synthetic-session", "publisher.example.test", "/", null, true, true)];

        // Signing in rechecks articles that were read without the session and kept only their excerpt.
        Assert.True(await sessions.SaveAsync(alice, publisher, origin, cookies, default));
        Assert.Null(await Status());
        var first = Assert.IsType<NewsPublisherFetchSession>(await sessions.ReadForFetchAsync(alice, publisher, origin, default)).Revision;
        Assert.True(await sessions.SaveAsync(alice, publisher, origin, cookies, default));
        var second = Assert.IsType<NewsPublisherFetchSession>(await sessions.ReadForFetchAsync(alice, publisher, origin, default)).Revision;
        var options = Options.Create(new JobRunnerOptions());
        var currentUser = new TestCurrentUser(alice);
        var jobSignals = new JobSignals();
        var jobCache = new ProtectedCache(new EphemeralDataProtectionProvider());
        var queue = new PostgresJobQueue(new UserDbContextFactory(currentUser, contexts), currentUser, jobSignals, jobCache, changes);
        var systemJobs = new PostgresJobSystemStore(factory, options, changes, jobSignals, jobCache);
        await queue.EnqueueAsync(new TabWorkRequest("refresh", "news", "Refresh", Kind: JobKind.RefreshNews), replaySafe: true, default);
        var claimed = Assert.IsType<JobSnapshot>(await systemJobs.ClaimAsync(default));
        var lease = new JobLease(alice, claimed.Id, claimed.LeaseToken);

        // Read before the owner signed in again, or before they signed in at all: dropped, not saved over the new session.
        Assert.NotNull(await SaveAsync(Read(first)));
        Assert.NotNull(await SaveAsync(Read(null)));
        Assert.Null(await Status());

        // The current session's result is saved, and the publisher's rejection expires it in the same transaction.
        Assert.NotNull(await SaveAsync(Read(second), [new(publisher, second)]));
        Assert.Equal(ArticleAvailability.SignInRequired, await Status());
        var session = await db.NewsPublisherSessions.AsNoTracking().SingleAsync();
        Assert.Equal((NewsCredentialStatus.SignInRequired, (byte[]?)null), (session.Status, session.ProtectedState));

        Task<NewsRefreshOutcome?> SaveAsync(SourceArticle article, PublisherSessionFence[]? expired = null) =>
            refresh.SaveAsync(lease, Guid.NewGuid(), subscription, new FeedValidators("https://feeds.example.test/fixture.xml", null, null),
                null, [], new Dictionary<string, SourceArticle> { ["story"] = article }, null, false, default, null, expired);

        SourceArticle Read(Guid? revision) => new(ArticleAvailability.FullArticle, "Full article.",
            new ReadableArticle("Fixture", "Synthetic subscribers-only text.", null, null), CredentialOrigin: revision is null ? null : origin,
            PublisherId: revision is null ? null : publisher, Fence: new(publisher, revision));

        async Task<ArticleAvailability?> Status() =>
            await db.NewsEntries.AsNoTracking().Select(entry => entry.ArticleStatus).SingleAsync();
    }
}
