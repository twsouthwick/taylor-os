using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Calendar;

internal sealed class CalendarChangeSafety(CalendarStore store, IJobStateStore jobs, TimeProvider clock)
{
    internal async Task<CalendarConnection> RequireConnectionAsync(string alias, CancellationToken ct) =>
        await store.ReadConnectionAsync(alias, ct) ?? throw Stale();

    internal static async Task<bool> IsCurrentAsync(CalendarStore store, TayOsDbContextBase db, CalendarChangePlan plan, CancellationToken ct) =>
        plan.Destination == await store.ReadConnectionAsync(db, plan.Destination.Alias, ct)
        && (plan.Source is null || plan.Source == await store.ReadConnectionAsync(db, plan.Source.Alias, ct));

    internal async Task<IAsyncDisposable> GuardWriteAsync(JobLease lease, CalendarChangePlan plan, CancellationToken ct)
    {
        // Hold the owner lock through the request so reconnect or disconnect can't replace its grant mid-write.
        var db = await store.OpenLockedAsync(ct);
        var held = false;
        try
        {
            if (!await jobs.HoldsLeaseAsync(db, lease, lockForCommit: false, ct))
            {
                throw new OperationCanceledException("The calendar apply was cancelled or its lease was lost.", ct);
            }
            if (plan.Owner != lease.OwnerId || plan.Expires <= clock.GetUtcNow() || !await IsCurrentAsync(store, db, plan, ct))
            {
                throw new CalendarChangeRejectedException("The calendar connections or preview changed. Create a fresh preview.");
            }
            held = true;
            return db;
        }
        finally
        {
            if (!held)
            {
                await db.DisposeAsync();
            }
        }
    }

    internal static JobFailedException Stale() =>
        new("calendar_preview_stale",
            "The calendar connections, calendars or events changed, or the preview expired. Create a fresh preview.");
}

internal static class CalendarChangeSafetyRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddCalendarChangeSafety()
        {
            builder.Builder.Services.TryAddScoped<CalendarChangeSafety>();
            return builder;
        }
    }
}
