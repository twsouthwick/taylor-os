using System.Text.Json;
using Microsoft.EntityFrameworkCore;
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
            try
            {
                await curations.QueueDailyAsync(zone, date, ct);
            }
            catch (TodayPaperAlreadyCuratedException)
            {
                logger.LogInformation("Today's edition was already curated, so the daily curation was skipped.");
            }
        }
        await store.RecordTickAsync(settings, tick, ct);
    }
}

/// <summary>A scheduled run was not queued because a curated edition for its date already completed.</summary>
internal sealed class TodayPaperAlreadyCuratedException()
    : InvalidOperationException("A curated edition for this day already exists.");

/// <summary>
/// Admits scheduled Today Paper runs under the queue's owner lock, so the checks are atomic with manual curation and
/// with pausing. A run is queued only while the schedule is still enabled and due for that date in the same zone, and
/// not when a curated edition for that date already completed. Active curation is locked, so it can't complete between
/// this check and the queue's coalescing, which then acknowledges the scheduled request as that run. Manual curation
/// is admitted as before.
/// </summary>
internal sealed class TodayPaperDailyAdmission(IJobStateStore jobs, TimeProvider time, ILogger<TodayPaperDailyAdmission> logger)
    : IJobAdmissionPolicy
{
    private static readonly TimeSpan CompletedLookback = TimeSpan.FromDays(3);

    public JobKind Kind => TodayPaperJobKinds.CurateTodayPaper;

    public async Task<JobAdmissionDecision> AdmitAsync(TabWorkRequest request, TayOsDbContextBase context, CancellationToken ct)
    {
        if (!TodayPaperDailySchedule.TryParseRequest(request.Id, out var date))
            return new(null);

        var db = (TayOsDbContext)context;
        // A repeated request for a day already queued is acknowledged as that job by the queue.
        var key = $"request:{request.Id}";
        var owner = db.RequiredOwnerId;
        if (await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT 1 FROM jobs.jobs
                WHERE "OwnerId" = {owner} AND "IdempotencyKey" = {key}
            ) AS "Value"
            """).SingleAsync(ct))
            return new(null);

        var now = time.GetUtcNow();
        var schedule = await db.TodayPaperSchedules.AsNoTracking().SingleOrDefaultAsync(ct);
        if (schedule is not { Enabled: true, NextDueUtc: { } due } || due > now || schedule.TimeZoneId != request.Detail
            || CalendarAgenda.FindZone(schedule.TimeZoneId) is not { } zone || TodayPaperDailySchedule.LocalDate(now, zone) != date)
            throw new InvalidOperationException("The daily Today Paper schedule was paused or changed, so this run wasn't queued.");

        var kind = Kind.Name;
        var active = await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT 1 FROM jobs.jobs
                WHERE "OwnerId" = {owner} AND "Kind" = {kind} AND "Status" IN ('Queued', 'Running')
                FOR SHARE
            ) AS "Value"
            """).SingleAsync(ct);
        if (active)
            return new(null);

        var since = now - CompletedLookback;
        var completed = await jobs.Query(db)
            .Where(job => job.Kind == Kind && job.Status == WorkItemStatus.Completed && job.CompletedAt >= since)
            .OrderByDescending(job => job.Sequence).ToListAsync(ct);
        foreach (var job in completed)
        {
            try
            {
                if (jobs.TryReadResult(job, out var result)
                    && result?.GetSection<TodayPaperSnapshot>(TodayPaperSnapshot.SectionName)?.ToEdition().Date == date)
                    throw new TodayPaperAlreadyCuratedException();
            }
            catch (JsonException ex)
            {
                logger.LogWarning("A curated Today Paper could not be read ({FailureType}).", ex.GetType().Name);
            }
        }
        return new(null);
    }
}

/// <summary>Checks every minute for owners whose daily Today Paper curation is due, and runs each in its owner's scope.</summary>
internal sealed class TodayPaperScheduler(IOwnerScopeFactory scopes, TimeProvider time, ILogger<TodayPaperScheduler> logger)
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
        IReadOnlyList<Guid> due;
        await using (var scope = await scopes.CreateSystemScopeAsync())
        {
            due = await scope.ServiceProvider.GetRequiredService<ITodayPaperScheduleOwners>()
                .ListDueTodayPaperOwnersAsync(time.GetUtcNow(), ct);
        }

        foreach (var ownerId in due)
        {
            try
            {
                await using var userScope = await scopes.CreateOwnerScopeAsync(ownerId);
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
