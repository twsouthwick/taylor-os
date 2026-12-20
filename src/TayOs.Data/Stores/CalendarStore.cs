using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services;

internal enum CalendarWriteResult { Saved, LeaseLost, ConnectionChanged }

/// <summary>
/// The durable part of a calendar connection: its inclusion settings, last successful refresh and
/// shared-cache generation. Calendar events are never stored here; they live only in the shared cache.
/// </summary>
/// <param name="Provider">The stored provider key. The app decides from the provider's features what the connection supports.</param>
internal sealed record CalendarSettings(string Id, string Name, HashSet<string> Excluded, DateTimeOffset? SyncedAt,
    long CacheGeneration, string Provider);

internal interface ICalendarSyncStore
{
    Task<CalendarWriteResult> MarkSyncedAsync(JobLease lease, AccountGrant original, CancellationToken ct);
}

internal sealed class CalendarStore(IUserDbContextFactory contexts, TimeProvider clock)
    : ICalendarSyncStore
{
    private const int MaxCalendarIdLength = 1024;

    public async Task<CalendarSettings[]> ReadAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        var accounts = await WithCalendar(db).AsNoTracking().OrderBy(a => a.Mailbox.DisplayName).ThenBy(a => a.ConnectionId)
            .Select(a => new
            {
                a.ConnectionId, a.Mailbox.DisplayName, a.ExcludedCalendarIds, a.CalendarSyncedAt, a.Provider,
                Generation = db.ConnectionCacheGenerations.Where(g => g.ConnectionId == a.ConnectionId)
                    .Select(g => (long?)g.Generation).FirstOrDefault()
            })
            .ToArrayAsync(ct);
        return accounts.Select(a => new CalendarSettings(a.ConnectionId, a.DisplayName!,
            ParseExcluded(a.ExcludedCalendarIds), a.CalendarSyncedAt, a.Generation ?? 0, a.Provider)).ToArray();
    }

    /// <summary>
    /// Includes or excludes one calendar for the owner's connection. The caller checks that the calendar exists;
    /// returns false when the connection does not.
    /// </summary>
    public async Task<bool> SetIncludedAsync(string alias, string calendarId, bool included, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(calendarId) || calendarId.Length > MaxCalendarIdLength)
        {
            return false;
        }
        await using var locked = await contexts.CreateOwnerLockedAsync(ct);
        var db = locked.Db;
        var account = await WithCalendar(db).SingleOrDefaultAsync(a => a.ConnectionId == alias, ct);
        if (account is null)
        {
            return false;
        }
        var excluded = ParseExcluded(account.ExcludedCalendarIds);
        if (included ? excluded.Remove(calendarId) : excluded.Add(calendarId))
        {
            account.ExcludedCalendarIds = JsonSerializer.Serialize(excluded);
            await db.SaveChangesAsync(ct);
        }
        await locked.CommitAsync(ct);
        return true;
    }

    public Task<CalendarWriteResult> MarkSyncedAsync(JobLease lease, AccountGrant original, CancellationToken ct) =>
        SaveAsync(lease, original, current =>
        {
            current.CalendarSyncedAt = clock.GetUtcNow();
            return CalendarWriteResult.Saved;
        }, ct);

    private async Task<CalendarWriteResult> SaveAsync(JobLease lease, AccountGrant original,
        Func<ConnectedAccount, CalendarWriteResult> change, CancellationToken ct)
    {
        // Owner lock first, as reconnect takes it, then this attempt's lease; nothing commits unless both still hold.
        // The job's scope binds the lease owner as the current user.
        await using var locked = await contexts.CreateOwnerLockedAsync(ct);
        var db = locked.Db;
        LeaseOwner.Require(db, lease);
        if (await lease.LockAsync(db, ct) != JobLeaseState.Held)
        {
            return CalendarWriteResult.LeaseLost;
        }
        var current = await WithCalendar(db).SingleOrDefaultAsync(a => a.ConnectionId == original.ConnectionId, ct);
        if (current is null || current.Revision != original.Revision)
        {
            return CalendarWriteResult.ConnectionChanged;
        }
        var result = change(current);
        if (result == CalendarWriteResult.Saved)
        {
            await db.SaveChangesAsync(ct);
            await locked.CommitAsync(ct);
        }
        return result;
    }

    private static IQueryable<ConnectedAccount> WithCalendar(TayOsDbContext db) =>
        db.ConnectedAccounts.Where(a => (a.Capabilities & ConnectedAccountCapabilities.Calendar) != 0);

    private static HashSet<string> ParseExcluded(string? json) => json is null ? [] :
        JsonSerializer.Deserialize<HashSet<string>>(json) ?? throw new JsonException("The stored calendar selection is invalid.");
}
