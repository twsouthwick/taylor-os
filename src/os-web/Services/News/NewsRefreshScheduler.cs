using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services.News;

internal sealed class NewsRefreshOptions
{
    public bool ScheduleEnabled { get; set; } = true;
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(15);
}

internal sealed class NewsRefreshScheduler(
    IDbContextFactory<TayOsDbContext> contexts,
    IAgentOrchestratorService orchestrator,
    IOptions<NewsRefreshOptions> options,
    TimeProvider time,
    ILogger<NewsRefreshScheduler> logger) : BackgroundService
{
    internal static void AddNewsRefresh(IServiceCollection services)
    {
        services.AddOptions<NewsRefreshOptions>().BindConfiguration("NewsRefresh")
            .Validate(options => options.Interval >= TimeSpan.FromMinutes(1), "NewsRefresh interval must be at least one minute.")
            .ValidateOnStart();
        services.AddScoped<IJobHandler<NewsRefreshPayload>, NewsRefreshJobHandler>();
        services.AddSingleton(JobHandlerRegistration.For<NewsRefreshPayload>(JobKind.RefreshNews, replaySafe: true));
        services.AddHostedService<NewsRefreshScheduler>();
    }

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
                    await EnqueueDueAsync(stoppingToken);
                }
                catch (Exception ex) when (TransientDatabaseFailure.IsTransient(ex) && !stoppingToken.IsCancellationRequested)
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

    internal async Task EnqueueDueAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var dueBefore = now - options.Value.Interval;
        List<Guid> due;
        await using (var db = await contexts.CreateDbContextAsync(ct))
        {
            // Only owner IDs cross scopes; the queue rechecks eligibility under the owner's lock.
            var coalescing = PostgresJobQueue.CoalescingNewsJobs(db.Jobs.IgnoreQueryFilters(), dueBefore);
            due = await db.NewsSubscriptions.IgnoreQueryFilters().Where(feed => !feed.IsPaused)
                .Select(feed => feed.OwnerId).Distinct()
                .Where(owner => !coalescing.Any(job => job.OwnerId == owner)).ToListAsync(ct);
        }

        var slot = now.UtcTicks / options.Value.Interval.Ticks;
        foreach (var owner in due)
        {
            try
            {
                await orchestrator.QueueAsync(owner, new TabWorkRequest($"scheduled-news:{slot}",
                    NewsRefreshJobHandler.Source, NewsRefreshJobHandler.Title, Kind: JobKind.RefreshNews)
                {
                    ScheduledNewsDueBeforeUtc = dueBefore
                }, ct);
            }
            catch (OwnerMissingException)
            {
                logger.LogDebug("An owner was removed before its news refresh could be queued.");
            }
        }
    }
}
