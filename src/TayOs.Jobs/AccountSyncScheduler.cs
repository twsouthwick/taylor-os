using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Jobs;

/// <summary>
/// Runs every registered <see cref="AccountSyncSchedule"/>: it lists each owner's due connections, binds each account in
/// its owner's scope and queues the schedule's job when the account has the schedule's feature. It never reads account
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
        foreach (var (ownerId, alias) in due)
        {
            try
            {
                await using var userScope = await scopes.CreateOwnerScopeAsync(ownerId, ct);
                var services = userScope.ServiceProvider;
                var account = await services.GetRequiredService<IUserAccounts>().GetAsync(alias, ct);
                if (account?.Features[schedule.Feature] is null)
                {
                    continue;
                }

                await services.GetRequiredService<IAgentOrchestratorService>().QueueAsync(new TabWorkRequest(
                    $"account-sync:{schedule.Kind}:{alias}:{slot}", schedule.Source, schedule.Title,
                    Kind: schedule.Kind, ConnectionAlias: alias), ct);
                queued++;
            }
            catch (InvalidOperationException)
            {
                // The account was removed or changed after it was listed.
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
