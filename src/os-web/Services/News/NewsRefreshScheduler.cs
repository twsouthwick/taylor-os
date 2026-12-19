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
    internal static void AddNewsRefresh(IServiceCollection services)
    {
        services.AddOptions<NewsRefreshOptions>().BindConfiguration("NewsRefresh")
            .Validate(options => options.Interval >= TimeSpan.FromMinutes(1), "NewsRefresh interval must be at least one minute.")
            .ValidateOnStart();
        NewsPublisherCatalog.AddNewsPublishers(services);
        NewsRefreshJobHandler.AddServices(services);
        services.AddSingleton(JobHandlerRegistration.For<NewsRefreshPayload>(JobKind.RefreshNews, replaySafe: true));
        services.AddScoped<DigestNewsJobHandler>();
        services.AddSingleton<JobHandlerRegistration>(JobHandlerRegistration.For<DashboardJobPayload, DigestNewsJobHandler>(
            JobKind.DigestNews, replaySafe: true));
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
        await using var scope = await scopes.CreateSystemScopeAsync();
        var schedules = scope.ServiceProvider.GetRequiredService<INewsRefreshScheduleStore>();
        var orchestrator = scope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
        var now = time.GetUtcNow();
        var dueBefore = now - options.Value.Interval;
        var due = await schedules.ListDueOwnersAsync(dueBefore, ct);

        var slot = now.UtcTicks / options.Value.Interval.Ticks;
        foreach (var owner in due)
        {
            try
            {
                await orchestrator.QueueAsync(owner, new TabWorkRequest($"scheduled-news:{slot}",
                    NewsRefreshRequest.Source, NewsRefreshRequest.Title, Kind: JobKind.RefreshNews)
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
