using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

/// <summary>The current owner's daily Today Paper schedule.</summary>
internal sealed class TodayPaperScheduleStore(IUserDbContextFactory contexts, TimeProvider time)
{
    public Task<TodayPaperScheduleSettings?> ReadAsync(CancellationToken ct) => WithDatabaseAsync(ct, async db =>
        await db.TodayPaperSchedules.AsNoTracking().SingleOrDefaultAsync(ct) is { } schedule ? ToSettings(schedule) : null);

    /// <summary>Enables or pauses the schedule. Enabling looks first at the next run after now; it never curates a past run.</summary>
    public Task<TodayPaperScheduleSettings> SaveAsync(bool enabled, TimeOnly localTime, string timeZoneId, CancellationToken ct)
    {
        var zone = CalendarAgenda.FindZone(timeZoneId) ?? throw new ArgumentException("Choose a recognized time zone.", nameof(timeZoneId));
        localTime = new TimeOnly(localTime.Hour, localTime.Minute);
        return WithDatabaseAsync(ct, async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.LockUserAsync(ct);
            var schedule = await db.TodayPaperSchedules.SingleOrDefaultAsync(ct);
            if (schedule is null)
            {
                schedule = new TodayPaperSchedule { TimeZoneId = zone.Id };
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
            return ToSettings(schedule);
        });
    }

    /// <summary>
    /// Records a handled tick, unless the owner changed or paused the schedule since <paramref name="handled"/> was read.
    /// </summary>
    public Task RecordTickAsync(TodayPaperScheduleSettings handled, TodayPaperScheduleTick tick, CancellationToken ct) =>
        WithDatabaseAsync(ct, async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.LockUserAsync(ct);
            var schedule = await db.TodayPaperSchedules.SingleOrDefaultAsync(ct);
            if (schedule is not { Enabled: true } || schedule.LocalTime != handled.LocalTime
                || schedule.TimeZoneId != handled.TimeZoneId || schedule.NextDueUtc != handled.NextDueUtc)
                return false;
            schedule.NextDueUtc = tick.NextDueUtc;
            if (tick.EditionDate is { } date && (schedule.LastEditionDate is not { } last || last < date))
                schedule.LastEditionDate = date;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        });

    private static TodayPaperScheduleSettings ToSettings(TodayPaperSchedule schedule) =>
        new(schedule.Enabled, schedule.LocalTime, schedule.TimeZoneId, schedule.NextDueUtc, schedule.LastEditionDate);

    private Task<T> WithDatabaseAsync<T>(CancellationToken ct, Func<TayOsDbContext, Task<T>> operation) =>
        PersistenceAccessException.TranslateAsync(async () =>
        {
            await using var db = await contexts.CreatePlatformDbContextAsync(ct);
            return await operation(db);
        });
}

/// <summary>
/// Admits a scheduled Today Paper run only while the owner's schedule is still enabled, due and in the same time zone,
/// checked under the queue's owner lock, so pausing or changing the schedule while a tick is in flight queues nothing.
/// Manual curation is admitted as before.
/// </summary>
internal sealed class TodayPaperDailyAdmission(TimeProvider time) : IJobAdmissionPolicy
{
    public JobKind Kind => TodayPaperJobKinds.CurateTodayPaper;

    public async Task<JobAdmissionDecision> AdmitAsync(TabWorkRequest request, TayOsDbContextBase db, CancellationToken ct)
    {
        if (TodayPaperDailySchedule.IsScheduledRequest(request.Id))
        {
            var schedule = await ((TayOsDbContext)db).TodayPaperSchedules.AsNoTracking().SingleOrDefaultAsync(ct);
            if (schedule is not { Enabled: true, NextDueUtc: { } due } || due > time.GetUtcNow() || schedule.TimeZoneId != request.Detail)
                throw new InvalidOperationException("The daily Today Paper schedule was paused or changed, so this run wasn't queued.");
        }
        return new(null);
    }
}
