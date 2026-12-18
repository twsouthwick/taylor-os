using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

internal interface ICalendarChangeSafety
{
    Task<CalendarConnection?> ReadAsync(Guid owner, string alias, CancellationToken ct);
    Task<IAsyncDisposable> GuardWriteAsync(JobLease lease, CalendarChangePlan plan, CancellationToken ct);
}

internal sealed class CalendarChangeSafety(OwnerScopedDbContextFactory contexts, TimeProvider clock) : ICalendarChangeSafety
{
    public async Task<CalendarConnection?> ReadAsync(Guid owner, string alias, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        return await ReadAsync(db, alias, ct);
    }

    internal static Task<CalendarConnection?> ReadAsync(TayOsDbContext db, string alias, CancellationToken ct) =>
        db.ConnectedAccounts.Where(account => account.ConnectionId == alias
            && account.Provider == ConnectedAccountProviders.Graph
            && (account.Capabilities & ConnectedAccountCapabilities.Calendar) != 0)
            .Select(account => new CalendarConnection(account.ConnectionId, account.Revision,
                db.ConnectionCacheGenerations.Where(generation => generation.ConnectionId == account.ConnectionId)
                    .Select(generation => (long?)generation.Generation).SingleOrDefault() ?? 0))
            .SingleOrDefaultAsync(ct);

    internal static async Task<bool> IsCurrentAsync(TayOsDbContext db, CalendarChangePlan plan, CancellationToken ct) =>
        plan.Destination == await ReadAsync(db, plan.Destination.Alias, ct)
        && (plan.Source is null || plan.Source == await ReadAsync(db, plan.Source.Alias, ct));

    public async Task<IAsyncDisposable> GuardWriteAsync(JobLease lease, CalendarChangePlan plan, CancellationToken ct)
    {
        var db = await contexts.CreateDbContextAsync(lease.OwnerId, ct);
        var held = false;
        try
        {
            // Hold the owner lock through the request so an app reconnect or disconnect cannot replace its grant mid-write.
            await db.Database.BeginTransactionAsync(ct);
            await OwnerScopedDbContextFactory.LockOwnerAsync(db, lease.OwnerId, ct);
            var active = await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS(SELECT 1 FROM jobs WHERE "OwnerId" = {lease.OwnerId} AND "Id" = {lease.JobId}
                    AND "Kind" = {JobKind.ApplyCalendarChanges.ToString()}
                    AND "Status" = 'Running' AND "LeaseToken" = {lease.Token}
                    AND "LeaseUntil" > clock_timestamp() AND NOT "CancelRequested") AS "Value"
                """).SingleAsync(ct);
            if (!active)
            {
                throw new OperationCanceledException("The calendar apply was cancelled or its lease was lost.", ct);
            }
            if (plan.Owner != lease.OwnerId || plan.Expires <= clock.GetUtcNow() || !await IsCurrentAsync(db, plan, ct))
            {
                throw new CalendarChangeRejectedException("The Outlook connections or preview changed. Create a fresh preview.");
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
}
