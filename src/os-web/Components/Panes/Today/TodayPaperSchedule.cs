using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Today;

/// <summary>The current owner's daily curation schedule, as the Today Paper page reads and changes it.</summary>
internal interface ITodayPaperSchedule
{
    Task<TodayPaperScheduleSettings?> ReadAsync(CancellationToken ct);
    Task<TodayPaperScheduleSettings> SaveAsync(bool enabled, TimeOnly localTime, string timeZoneId, CancellationToken ct);
}

/// <summary>
/// Runs the current owner's due daily curation: queues the existing curation job for today's local edition unless the
/// schedule already handled that date or a curated edition for it was already completed, then advances the schedule.
/// </summary>
internal sealed class TodayPaperDailyCuration(TodayPaperScheduleStore store, ITodayPaperCurations curations, TimeProvider time,
    ILogger<TodayPaperDailyCuration> logger) : ITodayPaperSchedule
{
    public Task<TodayPaperScheduleSettings?> ReadAsync(CancellationToken ct) => store.ReadAsync(ct);

    public Task<TodayPaperScheduleSettings> SaveAsync(bool enabled, TimeOnly localTime, string timeZoneId, CancellationToken ct) =>
        store.SaveAsync(enabled, localTime, timeZoneId, ct);

    public async Task RunDueAsync(CancellationToken ct)
    {
        if (await store.ReadAsync(ct) is not { Enabled: true, NextDueUtc: { } due } settings)
            return;
        var now = time.GetUtcNow();
        if (now < due)
            return;

        var zone = CalendarAgenda.FindZone(settings.TimeZoneId) ?? TimeZoneInfo.Utc;
        var tick = TodayPaperDailySchedule.Tick(now, settings.LocalTime, zone, settings.LastEditionDate);
        if (tick.EditionDate is { } date)
        {
            var completed = (await curations.ReadAsync(ct)).Completed;
            if (completed is not null && TodayPaperDailySchedule.LocalDate(completed.PreparedAt, zone) == date)
                logger.LogInformation("Today's edition was already curated, so the daily curation was skipped.");
            else
                await curations.QueueDailyAsync(zone, date, ct);
        }
        await store.RecordTickAsync(settings, tick, ct);
    }
}

/// <summary>Checks every minute for owners whose daily Today Paper curation is due, and runs each in its owner's scope.</summary>
internal sealed class TodayPaperScheduler(IServiceScopeFactory scopes, TimeProvider time, ILogger<TodayPaperScheduler> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        try
        {
            do
            {
                try
                {
                    await RunDueAsync(stoppingToken);
                }
                catch (Exception ex) when (TransientDatabaseFailure.IsTransient(ex) && !stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Could not schedule daily Today Paper curation; trying again later.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async Task RunDueAsync(CancellationToken ct)
    {
        IReadOnlyList<TayOsUser> due;
        await using (var scope = await scopes.CreateSystemScopeAsync())
        {
            due = await scope.ServiceProvider.GetRequiredService<ITodayPaperScheduleOwners>()
                .ListDueTodayPaperOwnersAsync(time.GetUtcNow(), ct);
        }

        foreach (var user in due)
        {
            try
            {
                await using var userScope = await scopes.CreateUserScopeAsync(user);
                await userScope.ServiceProvider.GetRequiredService<TodayPaperDailyCuration>().RunDueAsync(ct);
            }
            catch (OwnerMissingException)
            {
                logger.LogDebug("An owner was removed before their daily Today Paper could be queued.");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // One owner's failure doesn't stop the others. The schedule isn't advanced, so it's tried again next tick.
                logger.LogWarning("Could not queue an owner's daily Today Paper ({FailureType}).", ex.GetType().Name);
            }
        }
    }
}

internal static class TodayPaperScheduleRegistration
{
    internal static IServiceCollection AddTodayPaperSchedule(this IServiceCollection services)
    {
        services.TryAddScoped<TodayPaperScheduleStore>();
        services.TryAddScoped<TodayPaperDailyCuration>();
        services.TryAddScoped<ITodayPaperSchedule>(sp => sp.GetRequiredService<TodayPaperDailyCuration>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobAdmissionPolicy, TodayPaperDailyAdmission>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, TodayPaperScheduler>());
        return services;
    }
}
