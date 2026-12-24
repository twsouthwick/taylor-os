using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Jobs;

/// <summary>
/// Runs every registered <see cref="AccountSyncSchedule"/>: it lists due connections, opens one scope per owner
/// and queues the schedule's job when an account has the schedule's feature. It never reads account
/// data itself.
/// </summary>
internal sealed class AccountSyncScheduler(
    IOwnerScopeFactory scopes,
    IEnumerable<AccountSyncSchedule> schedules,
    TimeProvider time,
    ITransientFailureDetector failures,
    ILogger<AccountSyncScheduler> logger) : BackgroundService
{
    private readonly AccountSyncSchedule[] _schedules = [.. schedules];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_schedules.Length == 0)
        {
            return;
        }

        var shortest = _schedules.Min(schedule => schedule.Interval);
        using var timer = new PeriodicTimer(shortest < TimeSpan.FromMinutes(1) ? shortest : TimeSpan.FromMinutes(1), time);
        try
        {
            do
            {
                foreach (var schedule in _schedules)
                {
                    try
                    {
                        await EnqueueDueAsync(schedule, stoppingToken);
                    }
                    catch (Exception ex) when (failures.IsTransient(ex) && !stoppingToken.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "Could not schedule {Kind} jobs; trying again later.", schedule.Kind);
                    }
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Queues <paramref name="schedule"/>'s job for each due account that has its feature, and returns how many.</summary>
    public async Task<int> EnqueueDueAsync(AccountSyncSchedule schedule, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        IReadOnlyList<(Guid OwnerId, string Alias)> due;
        await using (var scope = await scopes.CreateSystemScopeAsync())
        {
            due = await scope.ServiceProvider.GetRequiredService<IAccountSyncScheduleStore>()
                .ListDueAsync(schedule.Kind, now - schedule.Interval, ct);
        }

        // One request per account and interval slot, so a replay in the same slot returns the same job.
        var slot = now.UtcTicks / schedule.Interval.Ticks;
        var queued = 0;
        foreach (var owner in due.GroupBy(connection => connection.OwnerId))
        {
            AsyncServiceScope ownerScope;
            try
            {
                ownerScope = await scopes.CreateOwnerScopeAsync(owner.Key, ct);
            }
            catch (InvalidOperationException ex)
            {
                logger.LogDebug(ex, "Could not open an owner scope for scheduled {Kind} jobs.", schedule.Kind);
                continue;
            }

            await using var userScope = ownerScope;
            var services = userScope.ServiceProvider;
            var user = services.GetRequiredService<ITayOsUser>();
            foreach (var (_, alias) in owner)
            {
                var account = await user.ReadAccountAsync(alias, ct);
                if (account?.Features[schedule.Feature] is null)
                {
                    continue;
                }

                var orchestrator = services.GetRequiredService<IAgentOrchestratorService>();
                try
                {
                    await orchestrator.QueueAsync(new TabWorkRequest(
                        $"account-sync:{schedule.Kind}:{alias}:{slot}", schedule.Source, schedule.Title,
                        Kind: schedule.Kind, ConnectionAlias: alias), ct);
                    queued++;
                }
                catch (InvalidOperationException ex)
                {
                    // Admission can reject an account that was changed or removed after it was listed.
                    logger.LogDebug(ex, "Could not queue a scheduled {Kind} job for an account.", schedule.Kind);
                }
            }
        }
        return queued;
    }
}

internal static class AccountSyncSchedulerExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>Registers the scheduler that runs every module's <see cref="AccountSyncSchedule"/>.</summary>
        public IServiceCollection AddAccountSyncScheduler()
        {
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, AccountSyncScheduler>());
            return services;
        }
    }
}
