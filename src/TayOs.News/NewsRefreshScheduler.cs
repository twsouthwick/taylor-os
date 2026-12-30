using System.Text.Json;
using Microsoft.Extensions.Options;

namespace TayOs.News;

internal sealed class NewsRefreshOptions
{
    public bool ScheduleEnabled { get; set; } = true;
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(15);
}

internal sealed class NewsRefreshScheduler(
    IOwnerScopeFactory scopes,
    INewsRefreshDueOwners dueOwners,
    IOptions<NewsRefreshOptions> options,
    TimeProvider time,
    ITransientFailureDetector failures,
    ILogger<NewsRefreshScheduler> logger) : BackgroundService, IScheduledWork
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.ScheduleEnabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        try
        {
            do
            {
                try
                {
                    await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (failures.IsTransient(ex) && !stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Could not schedule news refresh; trying again later.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// The refresh request for one schedule slot. Its ID is the same for every request in the slot, and a refresh that
    /// finished after <paramref name="dueBefore"/> satisfies it.
    /// </summary>
    internal static TabWorkRequest ScheduledRefresh(long slot, DateTimeOffset dueBefore) =>
        new($"scheduled-news:{slot}", NewsRefreshRequest.Source, NewsRefreshRequest.Title, Kind: NewsJobKinds.RefreshNews)
        {
            ScheduledDueBeforeUtc = dueBefore
        };

    /// <summary>Queues a scheduled refresh for each owner whose News is due.</summary>
    public async Task RunOnceAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var dueBefore = now - options.Value.Interval;
        var due = await dueOwners.ListAsync(dueBefore, ct);

        var slot = now.UtcTicks / options.Value.Interval.Ticks;
        foreach (var ownerId in due)
        {
            try
            {
                await using var user = await scopes.OpenUserAsync(ownerId, ct);
                await user.Jobs.QueueAsync(ScheduledRefresh(slot, dueBefore), ct);
            }
            catch (InvalidOperationException)
            {
                logger.LogDebug("An owner was removed or changed before its news refresh could be queued.");
            }
        }
    }
}

/// <summary>Only owner IDs cross scopes; the queue rechecks eligibility under the owner's lock.</summary>
internal sealed class NewsRefreshDueOwners(IOwnerScopeFactory scopes) : INewsRefreshDueOwners
{
    public async Task<IReadOnlyList<Guid>> ListAsync(DateTimeOffset dueBefore, CancellationToken ct)
    {
        await using var scope = await scopes.CreateSystemScopeAsync();
        var system = scope.ServiceProvider;
        await using var db = await system.GetRequiredService<ISystemDbContextFactory>().CreateDbContextAsync(ct);
        var jobs = system.GetRequiredService<IJobStateStore>().Query(db);
        var kind = NewsJobKinds.RefreshNews;
        var owners = NewsLocalFeeds.ActiveWebSubscriptions(db).IgnoreQueryFilters().Where(feed => !feed.FeedSignInRequired)
            .Select(feed => feed.OwnerId)
            .Union(db.NewsOpmlLists.IgnoreQueryFilters().Select(list => list.OwnerId));
        return await owners.Where(owner => !jobs.Any(job => job.OwnerId == owner && job.Kind == kind
                && (job.Status == WorkItemStatus.Queued || job.Status == WorkItemStatus.Running || job.UpdatedAt > dueBefore)))
            .ToListAsync(ct);
    }
}

/// <summary>Saves the owner's active feeds and followed lists in a News refresh job when it's queued.</summary>
internal sealed class NewsRefreshAdmission : IJobAdmissionPolicy
{
    public JobKind Kind => NewsJobKinds.RefreshNews;

    public async Task<JobAdmissionDecision> AdmitAsync(ITayOsUser user, TabWorkRequest request, TayOsDbContextBase db, CancellationToken ct)
    {
        var subscriptionIds = await NewsLocalFeeds.ActiveWebSubscriptions(db).Where(feed => !feed.FeedSignInRequired)
            .OrderBy(feed => feed.Id).Select(feed => feed.Id).ToArrayAsync(ct);
        if (request.ScheduledDueBeforeUtc is null)
        {
            var local = await NewsLocalFeeds.ReadAsync(user, ct);
            subscriptionIds = [.. subscriptionIds, .. local.Select(source => source.Id)];
        }
        var opmlListIds = await db.NewsOpmlLists.OrderBy(list => list.Id).Select(list => list.Id).ToArrayAsync(ct);
        return new(request.ConnectionAlias) { Payload = JsonSerializer.Serialize(new NewsRefreshPayload(subscriptionIds, opmlListIds)) };
    }
}

public static class NewsModule
{
    // News refresh and the News digest are owner-wide, so they share their own lane.
    private const string NewsLane = ":news";

    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Registers News: the <c>news</c> schema, feed subscriptions and OPML lists, refresh and digest jobs, the refresh
        /// schedule, article reading, publisher sign-in, the News pane's read APIs and the News agent tool.
        /// </summary>
        public ITayOsBuilder AddNews()
        {
            var services = tayOs.Builder.Services;
            if (services.Any(d => d.ServiceType == typeof(NewsRefreshScheduler)))
            {
                return tayOs;
            }

            services.AddOptions<NewsRefreshOptions>().BindConfiguration("NewsRefresh")
                .Validate(options => options.Interval >= TimeSpan.FromMinutes(1), "NewsRefresh interval must be at least one minute.")
                .ValidateOnStart();
            tayOs.AddNewsModel();
            tayOs.AddNewsFeedSources();
            tayOs.AddNewsAgentTools();
            tayOs.AddTodaySourceRequirement<NewsTodaySource>();
            tayOs.AddTodayPaperContributor<NewsPaperContributor>();
            services.TryAddSingleton(TimeProvider.System);
            services.AddNewsFetching();
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobAdmissionPolicy, NewsRefreshAdmission>());
            services.TryAddSingleton<IArticleReader, ArticleReader>();
            NewsRefreshJobHandler.AddServices(services);
            // A scheduled refresh is acknowledged as an active one, or one that finished since it was due.
            tayOs.AddJob<NewsRefreshPayload, IJobHandler<NewsRefreshPayload>>(NewsJobKinds.RefreshNews, replaySafe: true,
                lane: NewsLane, coalescing: JobCoalescing.SameKindOrFinishedSinceDue, connection: JobConnection.None,
                labels: new(NewsRefreshRequest.Source, NewsRefreshRequest.Title),
                connectionNotUsedMessage: "News refresh does not use a mailbox connection.");
            tayOs.AddNewsDigestAgent(NewsLane);
            services.AddNewsSettings();
            services.TryAddSingleton<INewsRefreshDueOwners, NewsRefreshDueOwners>();
            services.AddSingleton<NewsRefreshScheduler>();
            services.AddHostedService(sp => sp.GetRequiredService<NewsRefreshScheduler>());
            services.AddSingleton<IScheduledWork>(sp => sp.GetRequiredService<NewsRefreshScheduler>());
            return tayOs;
        }
    }
}
