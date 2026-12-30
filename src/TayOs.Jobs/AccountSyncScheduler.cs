using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Jobs;

/// <summary>
/// Runs every registered <see cref="AccountSyncSchedule"/>: it lists every owner's due connections, opens each owner's
/// user and queues the schedule's job when an account has the schedule's feature. It never reads account data itself.
/// </summary>
internal sealed class AccountSyncScheduler(
    IOwnerScopeFactory scopes,
    IAccountSyncDueConnections dueConnections,
    IEnumerable<AccountSyncSchedule> schedules,
    TimeProvider time,
    ITransientFailureDetector failures,
    ILogger<AccountSyncScheduler> logger) : BackgroundService, IScheduledWork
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
                await RunOnceAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Runs every schedule once. A schedule's transient failure is logged and doesn't stop the others.</summary>
    public async Task RunOnceAsync(CancellationToken ct)
    {
        foreach (var schedule in _schedules)
        {
            try
            {
                await EnqueueDueAsync(schedule, ct);
            }
            catch (Exception ex) when (failures.IsTransient(ex) && !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not schedule {Kind} jobs; trying again later.", schedule.Kind);
            }
        }
    }

    /// <summary>Queues <paramref name="schedule"/>'s job for each due account that has its feature.</summary>
    private async Task EnqueueDueAsync(AccountSyncSchedule schedule, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var due = await dueConnections.ListAsync(schedule.Kind, now - schedule.Interval, ct);

        // One request per account and interval slot, so a replay in the same slot returns the same job.
        var slot = now.UtcTicks / schedule.Interval.Ticks;
        foreach (var owner in due.GroupBy(connection => connection.OwnerId))
        {
            IOpenTayOsUser opened;
            try
            {
                opened = await scopes.OpenUserAsync(owner.Key, ct);
            }
            catch (InvalidOperationException ex)
            {
                logger.LogDebug(ex, "Could not open the owner's user for scheduled {Kind} jobs.", schedule.Kind);
                continue;
            }

            await using var user = opened;
            foreach (var (_, alias) in owner)
            {
                var account = await user.ReadAccountAsync(alias, ct);
                if (account?.Features[schedule.Feature] is null)
                {
                    continue;
                }

                try
                {
                    await user.Jobs.QueueAsync(new TabWorkRequest(
                        $"account-sync:{schedule.Kind}:{alias}:{slot}", schedule.Source, schedule.Title,
                        Kind: schedule.Kind, ConnectionAlias: alias), ct);
                }
                catch (InvalidOperationException ex)
                {
                    // Admission can reject an account that was changed or removed after it was listed.
                    logger.LogDebug(ex, "Could not queue a scheduled {Kind} job for an account.", schedule.Kind);
                }
            }
        }
    }
}

internal static class AccountSyncSchedulerExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>Registers the scheduler that runs every module's <see cref="AccountSyncSchedule"/>.</summary>
        public IServiceCollection AddAccountSyncScheduler()
        {
            if (services.Any(descriptor => descriptor.ServiceType == typeof(AccountSyncScheduler)))
                return services;
            services.TryAddSingleton(TimeProvider.System);
            services.AddSingleton<AccountSyncScheduler>();
            services.AddHostedService(sp => sp.GetRequiredService<AccountSyncScheduler>());
            services.AddSingleton<IScheduledWork>(sp => sp.GetRequiredService<AccountSyncScheduler>());
            return services;
        }
    }
}
