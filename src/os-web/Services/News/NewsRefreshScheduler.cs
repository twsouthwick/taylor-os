using Microsoft.Extensions.DependencyInjection.Extensions;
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
    IServiceScopeFactory scopes,
    IOptions<NewsRefreshOptions> options,
    TimeProvider time,
    ILogger<NewsRefreshScheduler> logger) : BackgroundService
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
        await using var scope = await scopes.CreateSystemScopeAsync();
        var schedules = scope.ServiceProvider.GetRequiredService<INewsRefreshScheduleStore>();
        var now = time.GetUtcNow();
        var dueBefore = now - options.Value.Interval;
        var due = await schedules.ListDueOwnersAsync(dueBefore, ct);

        var slot = now.UtcTicks / options.Value.Interval.Ticks;
        foreach (var user in due)
        {
            try
            {
                await using var userScope = await scopes.CreateUserScopeAsync(user);
                await userScope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>()
                    .QueueAsync(JobAdmission.ScheduledNewsRefresh(slot, dueBefore), ct);
            }
            catch (OwnerMissingException)
            {
                logger.LogDebug("An owner was removed before its news refresh could be queued.");
            }
        }
    }
}

internal static class NewsExtensions
{
    // News refresh and the News digest are owner-wide, so they share their own lane.
    private const string NewsLane = ":news";

    extension(ITayOsBuilder tayOs)
    {
        /// <summary>Registers news refresh and digests: their jobs, the refresh schedule, article reading and publisher sign-in.</summary>
        public ITayOsBuilder AddNews()
        {
            var services = tayOs.Builder.Services;
            if (services.Any(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(NewsRefreshScheduler)))
            {
                return tayOs;
            }

            services.AddOptions<NewsRefreshOptions>().BindConfiguration("NewsRefresh")
                .Validate(options => options.Interval >= TimeSpan.FromMinutes(1), "NewsRefresh interval must be at least one minute.")
                .ValidateOnStart();
            services.AddNewsFetching();
            services.TryAddScoped<INewsRefreshStore, NewsRefreshStore>();
            services.TryAddSingleton<IArticleReader, ArticleReader>();
            NewsPublisherCatalog.AddNewsPublishers(services);
            NewsRefreshJobHandler.AddServices(services);
            // A scheduled refresh is acknowledged as an active one, or one that finished since it was due.
            tayOs.AddJob<NewsRefreshPayload, IJobHandler<NewsRefreshPayload>>(NewsJobKinds.RefreshNews, replaySafe: true,
                lane: NewsLane, coalescing: JobCoalescing.SameKindOrFinishedSinceDue, connection: JobConnection.None);
            tayOs.AddJob<DashboardJobPayload, DigestNewsJobHandler>(NewsJobKinds.DigestNews, replaySafe: true,
                lane: NewsLane, coalescing: JobCoalescing.SameKind, connection: JobConnection.None);
            services.AddHostedService<NewsRefreshScheduler>();
            return tayOs;
        }
    }
}
