using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Hosting;
using TayOs.Provider.Rss;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Tests.Infrastructure;

/// <summary>
/// News composed with <c>AddNews()</c> and RSS over a migrated PostgreSQL database, with the platform's job queue and
/// users. Owners open through the real user host, so <c>user.News</c> and the stores News registers are the production
/// ones. News's public HTTP client answers from <see cref="Respond"/>.
/// </summary>
internal sealed class NewsPostgresHost : IAsyncDisposable
{
    private readonly List<IAsyncDisposable> _owned = [];
    private PostgresTestDatabase _database = null!;

    private NewsPostgresHost(TimeProvider time)
    {
        Time = time;
        Http = new((request, ct) => request.RequestUri!.AbsolutePath == "/robots.txt"
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))
            : RespondAsync is { } respond ? respond(request, ct) : Task.FromResult(Respond(request)));
    }

    /// <summary>The host's clock. The worker polls on it, so a fake clock suits only tests that don't run the worker.</summary>
    public TimeProvider Time { get; }

    /// <summary>When an inserted entry was first seen, unless it says otherwise.</summary>
    public static DateTimeOffset Start { get; } = new(2026, 12, 16, 8, 0, 0, TimeSpan.Zero);

    /// <summary>Answers News's public requests. Robots requests get 404.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } =
        _ => throw new InvalidOperationException("This test doesn't expect News to fetch anything.");

    /// <summary>Answers News's public requests asynchronously instead of <see cref="Respond"/>, when set.</summary>
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? RespondAsync { get; set; }

    public ScriptedHttpHandler Http { get; }

    public ServiceProvider Services { get; private set; } = null!;

    public IDbContextFactory<TayOsDbContext> Factory { get; private set; } = null!;

    public static async Task<NewsPostgresHost> CreateAsync(PostgresFixture postgres, TimeProvider? time = null)
    {
        var host = new NewsPostgresHost(time ?? TimeProvider.System);
        try
        {
            await host.InitializeAsync(postgres);
            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    /// <summary>Signs in an owner and opens them, with News's features bound.</summary>
    public async Task<ITayOsUser> OpenAsync(string name) =>
        await OpenAsync(await new AppUserStore(Factory, Time).ResolveAsync("https://login.example.test", name, null, default));

    /// <summary>Opens a signed-in owner again, as another request or the worker would.</summary>
    public async Task<ITayOsUser> OpenAsync(Guid owner)
    {
        var user = await Services.GetRequiredService<TayOsUsers>().OpenAsync(TestUsers.Identity(owner));
        _owned.Add(user);
        return user;
    }

    /// <summary>The store News registers for <paramref name="user"/>.</summary>
    public T Store<T>(ITayOsUser user) where T : class => Services.GetRequiredService<Func<ITayOsUser, T>>()(user);

    /// <summary>Follows <paramref name="url"/> for <paramref name="user"/> and returns its ID.</summary>
    public async Task<Guid> FollowAsync(ITayOsUser user, string url, string? title = null, bool paused = false)
    {
        var store = Store<INewsFeedStore>(user);
        var id = Assert.Single(await store.InsertAsync([new(new(url, new(title ?? url, null)), null)], default));
        if (paused)
        {
            var feed = Assert.Single(await store.ListAsync([], default), feed => feed.Id == id);
            Assert.Equal(NewsEditResult.Updated, await store.EditAsync(id, feed.Version, feed.Title, null, true, default));
        }
        return id;
    }

    /// <summary>Saves an entry as a refresh would have, for store queries that read saved entries.</summary>
    public async Task InsertEntryAsync(ITayOsUser user, Guid subscription, SavedEntry entry)
    {
        await using var db = new OwnerContexts(Factory).CreateDbContext(user.Id);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO news.entries ("OwnerId", "SubscriptionId", "Key", "ContentHash", "FeedTitle", "Title", "Url",
                "Excerpt", "PublishedAtUtc", "FirstSeenAtUtc", "ArticleStatus", "ArticleReason", "ArticleText",
                "ArticleCredentialOrigin", "FromPrivateFeed")
            VALUES ({user.Id}, {subscription}, {entry.Key}, {entry.Key}, {"Fixture"}, {entry.Key}, {entry.Url},
                {entry.Excerpt}, {entry.PublishedAtUtc}, {entry.FirstSeenAtUtc ?? Start}, {(int?)entry.ArticleStatus},
                {entry.ArticleReason}, {entry.ArticleText}, {entry.CredentialOrigin}, {entry.FromPrivateFeed})
            """);
    }

    /// <summary>A saved entry's article columns, read back after a store changed them.</summary>
    public async Task<SavedArticle> ReadArticleAsync(ITayOsUser user, string key)
    {
        await using var db = new OwnerContexts(Factory).CreateDbContext(user.Id);
        return await db.Database.SqlQuery<SavedArticle>($"""
            SELECT "Key", "Excerpt", "ArticleText", "ArticleStatus", "ArticleReason"
            FROM news.entries WHERE "OwnerId" = {user.Id} AND "Key" = {key}
            """).SingleAsync();
    }

    /// <summary>Every saved entry's article columns for the owner.</summary>
    public async Task<List<SavedArticle>> ReadArticlesAsync(ITayOsUser user)
    {
        await using var db = new OwnerContexts(Factory).CreateDbContext(user.Id);
        return await db.Database.SqlQuery<SavedArticle>($"""
            SELECT "Key", "Excerpt", "ArticleText", "ArticleStatus", "ArticleReason"
            FROM news.entries WHERE "OwnerId" = {user.Id}
            """).ToListAsync();
    }

    /// <summary>Every saved entry for the owner, as a refresh stored it.</summary>
    public async Task<List<SavedRow>> ReadEntriesAsync(ITayOsUser user)
    {
        await using var db = new OwnerContexts(Factory).CreateDbContext(user.Id);
        return await db.Database.SqlQuery<SavedRow>($"""
            SELECT "SubscriptionId", "Key", "ContentHash", "Title", "Excerpt", "FirstSeenAtUtc"
            FROM news.entries WHERE "OwnerId" = {user.Id}
            """).ToListAsync();
    }

    /// <summary>The RSS provider's saved validators for the owner's feeds and lists.</summary>
    public async Task<List<RssStateRow>> ReadRssStatesAsync(ITayOsUser user)
    {
        await using var db = new OwnerContexts(Factory).CreateDbContext(user.Id);
        return await db.Database.SqlQuery<RssStateRow>($"""
            SELECT "OwnerId", "SubscriptionId", "OpmlListId", "ETag", "ValidatorUrl", "CredentialRevision"
            FROM rss.rss_feed_state WHERE "OwnerId" = {user.Id}
            """).ToListAsync();
    }

    /// <summary>Queues a refresh for the owner and claims it, as the worker would, so a store write can use its lease.</summary>
    public async Task<NewsRefreshFence> ClaimRefreshAsync(ITayOsUser user)
    {
        var claim = await QueueAndClaimAsync(user, new("refresh", "news", "Refresh news feeds", Kind: NewsJobKinds.RefreshNews));
        return new(user.Id, claim.Id, claim.LeaseToken, claim.ExecutionId);
    }

    /// <summary>Queues and claims a News digest for the owner, then finishes it with <paramref name="result"/>.</summary>
    public async Task FinishDigestAsync(ITayOsUser user, string run, WorkItemStatus status, JobResult? result)
    {
        var claim = await QueueAndClaimAsync(user, new(run, "news", "Refresh News digest", Detail: "Grouped digest", Kind: NewsJobKinds.DigestNews));
        await using var scope = Services.CreateAsyncScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<JobSystemStore>().FinishAsync(claim, status,
            status == WorkItemStatus.Completed ? "Done." : "Invalid citations.",
            status == WorkItemStatus.Completed ? null : "invalid_ai_output", result, TimeSpan.Zero, default));
    }

    private async Task<JobSnapshot> QueueAndClaimAsync(ITayOsUser user, TabWorkRequest request)
    {
        var job = await user.Jobs.QueueAsync(request);
        await using var scope = Services.CreateAsyncScope();
        var claim = Assert.IsType<JobSnapshot>(await scope.ServiceProvider.GetRequiredService<JobSystemStore>().ClaimAsync(default));
        Assert.Equal(job.Id, claim.Id.ToString());
        return claim;
    }

    /// <summary>Runs queued jobs until the host is disposed.</summary>
    public async Task StartWorkerAsync()
    {
        var worker = Services.GetServices<IHostedService>().OfType<JobWorker>().Single();
        await worker.StartAsync(default);
        _owned.Add(new Stopping(() => worker.StopAsync(default)));
    }

    /// <summary>Queues a News refresh for the owner and waits for it to finish.</summary>
    public async Task<WorkItemProgress> RefreshAsync(ITayOsUser user, string run)
    {
        var job = await user.Jobs.QueueAsync(new(run, "news", "Refresh news feeds", Kind: NewsJobKinds.RefreshNews));
        return await NewsRefreshTests.WaitAsync(user, job.Id, item => item.IsTerminal);
    }

    public async ValueTask DisposeAsync()
    {
        for (var i = _owned.Count - 1; i >= 0; i--)
        {
            await _owned[i].DisposeAsync();
        }
        if (Services is not null)
        {
            await Services.DisposeAsync();
        }
        if (_database is not null)
        {
            await _database.DisposeAsync();
        }
        Http.Dispose();
    }

    private async Task InitializeAsync(PostgresFixture postgres)
    {
        _database = await postgres.CreateNewsMigratedAsync();
        Factory = _database.CreateNewsContextFactory();
        var builder = NewsTestDatabase.Builder();
        builder.TayOs.AddSystemDbContextFactory().AddJobs();
        var services = builder.Services;
        services.AddLogging();
        services.AddSingleton<TimeProvider>(Time);
        services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        services.AddSingleton<ISharedCache, PassThroughSharedCache>();
        services.AddSingleton(Factory);
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton(new ProtectedCache(new EphemeralDataProtectionProvider()));
        services.AddOwnerChanges();
        services.AddTaylorOsExecutionScopes();
        services.AddJobTestUser();
        services.Configure<JobRunnerOptions>(options =>
        {
            options.PollInterval = TimeSpan.FromMilliseconds(20);
            options.RetryDelay = TimeSpan.FromMilliseconds(100);
        });
        services.AddSingleton<IAgentWorkflowRuns, AdmittingWorkflowRuns>();
        services.AddHttpClient("news-public").ConfigurePrimaryHttpMessageHandler(() => Http);
        Services = services.BuildServiceProvider();
    }

    /// <summary>Agent runs that admit every entry-point request, so a digest can be queued and finished as its run would.</summary>
    private sealed class AdmittingWorkflowRuns : IAgentWorkflowRuns
    {
        public Task<JobAdmissionDecision> AdmitAsync(ITayOsUser user, AgentWorkflow workflow, TabWorkRequest request,
            TayOsDbContextBase db, CancellationToken ct) =>
            Task.FromResult(new JobAdmissionDecision(null) { Payload = System.Text.Json.JsonSerializer.Serialize(Guid.NewGuid()) });

        public Task<JobOutcome> RunAsync(AgentWorkflow workflow, Guid snapshotId, JobContext context, AgentWorkflowStep step,
            CancellationToken ct) => throw new NotSupportedException("These tests finish digest jobs directly.");
    }

    private sealed class Stopping(Func<Task> stop) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await stop();
    }
}

/// <summary>A saved entry to insert. Unset article columns mean no article was read.</summary>
internal sealed record SavedEntry(string Key, string? Url = null, string? Excerpt = "Synthetic text.",
    DateTimeOffset? PublishedAtUtc = null, DateTimeOffset? FirstSeenAtUtc = null, ArticleAvailability? ArticleStatus = null,
    string? ArticleReason = null, string? ArticleText = null, string? CredentialOrigin = null, bool FromPrivateFeed = false);

internal sealed record SavedArticle(string Key, string? Excerpt, string? ArticleText, int? ArticleStatus, string? ArticleReason);

internal sealed record SavedRow(Guid SubscriptionId, string Key, string ContentHash, string Title, string? Excerpt,
    DateTimeOffset FirstSeenAtUtc);

internal sealed record RssStateRow(Guid OwnerId, Guid? SubscriptionId, Guid? OpmlListId, string? ETag,
    string ValidatorUrl, Guid CredentialRevision);
