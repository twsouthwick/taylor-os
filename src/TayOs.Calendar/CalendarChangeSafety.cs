using TayOs.Models;
using TayOs.Services;

namespace TayOs.Calendar;

internal sealed class CalendarChangeSafety(ICalendarStore store, TimeProvider clock)
{
    internal async Task<CalendarConnection> RequireConnectionAsync(string alias, CancellationToken ct) =>
        await store.ReadConnectionAsync(alias, ct) ?? throw Stale();

    internal async Task<IAsyncDisposable> GuardWriteAsync(JobLease lease, CalendarChangePlan plan, CancellationToken ct)
    {
        // Hold the owner lock through the request so reconnect or disconnect can't replace its grant mid-write.
        var hold = await store.HoldWriteAsync(plan.Connections, Fence(lease), ct);
        try
        {
            if (hold.Result == CalendarWriteResult.LeaseLost)
            {
                throw new OperationCanceledException("The calendar apply was cancelled or its lease was lost.", ct);
            }
            if (!CalendarApplyPolicy.CanWrite(plan, lease, clock.GetUtcNow()) || hold.Result != CalendarWriteResult.Saved)
            {
                throw new CalendarChangeRejectedException("The calendar connections or preview changed. Create a fresh preview.");
            }
            return hold;
        }
        catch
        {
            await hold.DisposeAsync();
            throw;
        }
    }

    internal static CalendarJobFence Fence(JobLease lease) => new(lease.OwnerId, lease.JobId, lease.Token);

    internal static JobFailedException Stale() =>
        new("calendar_preview_stale",
            "The calendar connections, calendars or events changed, or the preview expired. Create a fresh preview.");
}
