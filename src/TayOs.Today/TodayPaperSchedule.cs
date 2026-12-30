using System.Text.Json;

namespace TayOs.Today;

/// <summary>The handed user's daily Today Paper schedule.</summary>
internal sealed class TodayPaperScheduleStore(IOwnerChangePublisher changes, TimeProvider time)
    : ITodayPaperSchedule, ITodayPaperScheduleStore
{
    public Task<TodayPaperScheduleSettings?> ReadAsync(ITayOsUser user, CancellationToken ct) => WithDatabaseAsync(user, ct, async db =>
        await db.TodayPaperSchedules.AsNoTracking().SingleOrDefaultAsync(ct) is { } schedule ? ToSettings(schedule) : null);

    /// <summary>Enables or pauses the schedule. Enabling looks first at the next run after now; it never curates a past run.</summary>
    public Task<TodayPaperScheduleSettings> SaveAsync(ITayOsUser user, bool enabled, TimeOnly localTime, string timeZoneId,
        CancellationToken ct)
    {
        var zone = TodayPaperTime.FindZone(timeZoneId) ?? throw new ArgumentException("Choose a recognized time zone.", nameof(timeZoneId));
        localTime = new TimeOnly(localTime.Hour, localTime.Minute);
        return WithDatabaseAsync(user, ct, async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.LockOwnerAsync(ct);
            var schedule = await db.TodayPaperSchedules.SingleOrDefaultAsync(ct);
            if (schedule is null)
            {
                schedule = new TodayPaperScheduleRow { TimeZoneId = zone.Id };
                db.TodayPaperSchedules.Add(schedule);
            }
            var now = time.GetUtcNow();
            schedule.Enabled = enabled;
            schedule.LocalTime = localTime;
            schedule.TimeZoneId = zone.Id;
            schedule.NextDueUtc = enabled ? TodayPaperDailySchedule.NextRunUtc(now, localTime, zone) : null;
            schedule.UpdatedAtUtc = now;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            changes.Publish(RequiredOwner(db), ChangeTopic.TodayPaperSchedule);
            return ToSettings(schedule);
        });
    }

    public Task<bool> RecordTickAsync(ITayOsUser user, TodayPaperScheduleSettings handled, TodayPaperScheduleTick tick,
        CancellationToken ct) =>
        WithDatabaseAsync(user, ct, async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.LockOwnerAsync(ct);
            var schedule = await db.TodayPaperSchedules.SingleOrDefaultAsync(ct);
            if (schedule is not { Enabled: true } || schedule.LocalTime != handled.LocalTime
                || schedule.TimeZoneId != handled.TimeZoneId || schedule.NextDueUtc != handled.NextDueUtc)
                return false;
            schedule.NextDueUtc = tick.NextDueUtc;
            if (tick.EditionDate is { } date && (schedule.LastEditionDate is not { } last || last < date))
                schedule.LastEditionDate = date;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            changes.Publish(RequiredOwner(db), ChangeTopic.TodayPaperSchedule);
            return true;
        });

    internal static Guid RequiredOwner(TayOsDbContextBase db) =>
        db.CurrentOwnerId ?? throw new InvalidOperationException("The Today Paper schedule needs an owner context.");

    private static TodayPaperScheduleSettings ToSettings(TodayPaperScheduleRow schedule) =>
        new(schedule.Enabled, schedule.LocalTime, schedule.TimeZoneId, schedule.NextDueUtc, schedule.LastEditionDate);

    private static Task<T> WithDatabaseAsync<T>(ITayOsUser user, CancellationToken ct, Func<TayOsDbContextBase, Task<T>> operation) =>
        PersistenceAccessException.TranslateAsync(async () =>
        {
            await using var db = await user.Data.CreateDbContextAsync(ct);
            return await operation(db);
        });
}

/// <summary>
/// Runs the handed user's due daily curation: queues the existing curation job for today's local edition unless the
/// schedule already handled that date or a curated edition for it was already completed, then advances the schedule.
/// </summary>
internal sealed class TodayPaperDailyCuration(ITodayPaperScheduleStore store, ITodayPaperCurations curations, TimeProvider time,
    ILogger<TodayPaperDailyCuration> logger)
{
    public async Task RunDueAsync(ITayOsUser user, CancellationToken ct)
    {
        if (await store.ReadAsync(user, ct) is not { Enabled: true, NextDueUtc: { } due } settings)
            return;
        var now = time.GetUtcNow();
        if (now < due)
            return;

        var zone = TodayPaperTime.FindZone(settings.TimeZoneId) ?? TimeZoneInfo.Utc;
        var tick = TodayPaperDailySchedule.Tick(now, settings.LocalTime, zone, settings.LastEditionDate);
        if (tick.EditionDate is { } date)
        {
            try
            {
                await curations.QueueDailyAsync(user, zone, date, ct);
            }
            catch (TodayPaperAlreadyCuratedException)
            {
                logger.LogInformation("Today's edition was already curated, so the daily curation was skipped.");
            }
        }
        await store.RecordTickAsync(user, settings, tick, ct);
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

    public async Task<JobAdmissionDecision> AdmitAsync(ITayOsUser user, TabWorkRequest request, TayOsDbContextBase db, CancellationToken ct)
    {
        if (!TodayPaperDailySchedule.TryParseRequest(request.Id, out var date))
            return new(null);

        // A repeated request for a day already queued is acknowledged as that job by the queue.
        var key = $"request:{request.Id}";
        var owner = TodayPaperScheduleStore.RequiredOwner(db);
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
            || TodayPaperTime.FindZone(schedule.TimeZoneId) is not { } zone || TodayPaperDailySchedule.LocalDate(now, zone) != date)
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
                    && TodayPaperSnapshot.ReadEdition(result)?.Date == date)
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

/// <summary>Checks every minute for owners whose daily Today Paper curation is due, and runs each as its opened user.</summary>
internal sealed class TodayPaperScheduler(IOwnerScopeFactory scopes, ITodayPaperDueOwners dueOwners, TodayPaperDailyCuration daily,
    TodayPaperFailures failures, TimeProvider time, ILogger<TodayPaperScheduler> logger) : BackgroundService, IScheduledWork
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
                    await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (failures.IsTransient(ex) && !stoppingToken.IsCancellationRequested)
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

    /// <summary>Runs the daily curation of each owner whose schedule is due.</summary>
    public async Task RunOnceAsync(CancellationToken ct)
    {
        var due = await dueOwners.ListAsync(time.GetUtcNow(), ct);
        foreach (var ownerId in due)
        {
            try
            {
                await using var user = await scopes.OpenUserAsync(ownerId, ct);
                await daily.RunDueAsync(user, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // One owner's failure, including an owner removed meanwhile, doesn't stop the others. The schedule isn't
                // advanced, so it's tried again next tick.
                logger.LogWarning("Could not queue an owner's daily Today Paper ({FailureType}).", ex.GetType().Name);
            }
        }
    }

}

/// <summary>Owners whose enabled schedule is due. Only owner IDs cross scopes; each schedule is reread in its owner's scope.</summary>
internal sealed class TodayPaperDueOwners(IOwnerScopeFactory scopes) : ITodayPaperDueOwners
{
    public async Task<IReadOnlyList<Guid>> ListAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var scope = await scopes.CreateSystemScopeAsync();
        await using var db = await scope.ServiceProvider.GetRequiredService<ISystemDbContextFactory>().CreateDbContextAsync(ct);
        return await db.TodayPaperSchedules.IgnoreQueryFilters().AsNoTracking()
            .Where(schedule => schedule.Enabled && schedule.NextDueUtc <= now)
            .Select(schedule => schedule.OwnerId).Distinct().ToListAsync(ct);
    }
}

internal static class TodayPaperScheduleRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddTodayPaperSchedule()
        {
            var services = builder.Builder.Services;
            services.TryAddSingleton<TodayPaperScheduleStore>();
            services.TryAddSingleton<ITodayPaperSchedule>(sp => sp.GetRequiredService<TodayPaperScheduleStore>());
            services.TryAddSingleton<ITodayPaperScheduleStore>(sp => sp.GetRequiredService<TodayPaperScheduleStore>());
            services.TryAddSingleton<ITodayPaperDueOwners, TodayPaperDueOwners>();
            services.TryAddSingleton<TodayPaperDailyCuration>();
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobAdmissionPolicy, TodayPaperDailyAdmission>());
            if (services.Any(descriptor => descriptor.ServiceType == typeof(TodayPaperScheduler)))
                return builder;
            services.AddSingleton<TodayPaperScheduler>();
            services.AddHostedService(sp => sp.GetRequiredService<TodayPaperScheduler>());
            services.AddSingleton<IScheduledWork>(sp => sp.GetRequiredService<TodayPaperScheduler>());
            return builder;
        }
    }
}
