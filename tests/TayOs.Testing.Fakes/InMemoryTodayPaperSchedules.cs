using System.Collections.Concurrent;
using TayOs.Models;
using TayOs.Services;
using TayOs.Today;

namespace TayOs.Testing.Fakes;

/// <summary>
/// Each owner's daily Today Paper schedule. An owner is due when its schedule is enabled and its next run is at or before
/// now, and a tick is recorded only if the schedule hasn't changed since it was read. It doesn't model the owner lock,
/// saving a schedule or the cross-owner query; keep those on PostgreSQL.
/// </summary>
public sealed class InMemoryTodayPaperSchedules : ITodayPaperDueOwners, ITodayPaperScheduleStore
{
    private readonly ConcurrentDictionary<Guid, TodayPaperScheduleSettings> _schedules = new();

    /// <summary>Sets an owner's saved schedule.</summary>
    public void Set(Guid ownerId, TodayPaperScheduleSettings schedule) => _schedules[ownerId] = schedule;

    /// <summary>The owner's saved schedule, or null when it has none.</summary>
    public TodayPaperScheduleSettings? Read(Guid ownerId) => _schedules.GetValueOrDefault(ownerId);

    public Task<IReadOnlyList<Guid>> ListAsync(DateTimeOffset now, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<Guid>>([.. _schedules
            .Where(owner => owner.Value is { Enabled: true, NextDueUtc: { } due } && due <= now)
            .Select(owner => owner.Key)
            .Order()]);
    }

    public Task<TodayPaperScheduleSettings?> ReadAsync(ITayOsUser user, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Read(user.Id));
    }

    public Task<bool> RecordTickAsync(ITayOsUser user, TodayPaperScheduleSettings handled, TodayPaperScheduleTick tick,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Read(user.Id) is not { Enabled: true } schedule || schedule.LocalTime != handled.LocalTime
            || schedule.TimeZoneId != handled.TimeZoneId || schedule.NextDueUtc != handled.NextDueUtc)
            return Task.FromResult(false);
        var last = tick.EditionDate is { } date && (schedule.LastEditionDate is not { } previous || previous < date)
            ? date : schedule.LastEditionDate;
        return Task.FromResult(_schedules.TryUpdate(user.Id, schedule with { NextDueUtc = tick.NextDueUtc, LastEditionDate = last },
            schedule));
    }
}
