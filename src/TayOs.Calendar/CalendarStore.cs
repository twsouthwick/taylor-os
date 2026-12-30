using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Calendar;

internal sealed class CalendarStore(ITayOsUser user, IConnectedAccountState accounts,
    IJobStateStore jobs, TimeProvider clock) : ICalendarStore
{
    private Task<TayOsDbContextBase> OpenAsync(CancellationToken ct) => user.Data.CreateDbContextAsync(ct);

    public async Task<IReadOnlyList<CalendarConnectionSettings>> ReadSettingsAsync(IReadOnlyCollection<string>? providerIds,
        CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var readable = WithCalendar(accounts, db);
        if (providerIds is not null)
        {
            var ids = providerIds.ToArray();
            readable = readable.Where(account => ids.Contains(account.Provider));
        }
        return await ReadSettingsAsync(db, readable, ct);
    }

    public async Task<CalendarConnectionSettings?> ReadSettingsAsync(string alias, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return (await ReadSettingsAsync(db, WithCalendar(accounts, db).Where(account => account.Alias == alias), ct)).SingleOrDefault();
    }

    private static async Task<CalendarConnectionSettings[]> ReadSettingsAsync(TayOsDbContextBase db,
        IQueryable<ConnectedAccountState> accounts, CancellationToken ct)
    {
        var rows = await accounts
            .OrderBy(account => account.DisplayName).ThenBy(account => account.Alias)
            .LeftJoin(db.CalendarSettings.AsNoTracking(), account => account.Alias, settings => settings.ConnectionAlias,
                (account, settings) => new { Account = account, Settings = settings })
            .ToArrayAsync(ct);
        return rows.Select(row => new CalendarConnectionSettings(
            new(row.Account.Alias, row.Account.Revision, row.Account.CacheGeneration), row.Account.DisplayName, row.Account.Provider,
            ParseExcluded(row.Settings?.ExcludedCalendarIds), ReadSelectionRevisions(row.Settings?.AgentSelectionRevisions),
            row.Settings?.SyncedAt)).ToArray();
    }

    public async Task<CalendarConnection?> ReadConnectionAsync(string alias, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return await ReadConnectionAsync(db, alias, ct);
    }

    private Task<CalendarConnection?> ReadConnectionAsync(TayOsDbContextBase db, string alias, CancellationToken ct) =>
        ReadConnectionAsync(accounts, db, alias, ct);

    internal static Task<CalendarConnection?> ReadConnectionAsync(IConnectedAccountState accounts, TayOsDbContextBase db,
        string alias, CancellationToken ct) =>
        WithCalendar(accounts, db).Where(account => account.Alias == alias)
            .Select(account => new CalendarConnection(account.Alias, account.Revision, account.CacheGeneration))
            .SingleOrDefaultAsync(ct);

    private Task<bool> AreCurrentAsync(TayOsDbContextBase db, IReadOnlyCollection<CalendarConnection> connections, CancellationToken ct) =>
        AreCurrentAsync(accounts, db, connections, ct);

    internal static async Task<bool> AreCurrentAsync(IConnectedAccountState accounts, TayOsDbContextBase db,
        IReadOnlyCollection<CalendarConnection> connections, CancellationToken ct)
    {
        foreach (var connection in connections)
        {
            if (connection != await ReadConnectionAsync(accounts, db, connection.Alias, ct))
            {
                return false;
            }
        }
        return true;
    }

    public async Task<bool> SetIncludedAsync(CalendarConnection connection, string calendarId, bool included, CancellationToken ct)
    {
        await using var db = await OpenLockedAsync(ct);
        if (connection != await ReadConnectionAsync(db, connection.Alias, ct))
        {
            return false;
        }
        var settings = await FindSettingsAsync(db, connection.Alias, ct);
        var excluded = ParseExcluded(settings?.ExcludedCalendarIds);
        if (included ? excluded.Remove(calendarId) : excluded.Add(calendarId))
        {
            settings ??= AddSettings(db, connection.Alias);
            settings.ExcludedCalendarIds = JsonSerializer.Serialize(excluded);
            if (!included)
            {
                var revisions = ReadSelectionRevisions(settings.AgentSelectionRevisions);
                revisions[calendarId] = Guid.NewGuid();
                settings.AgentSelectionRevisions = JsonSerializer.Serialize(revisions);
            }
            await db.SaveChangesAsync(ct);
        }
        await db.Database.CommitTransactionAsync(ct);
        return true;
    }

    public async Task<CalendarWriteResult> MarkSyncedAsync(CalendarConnection connection, CalendarJobFence fence, CancellationToken ct)
    {
        await using var db = await OpenLockedAsync(ct);
        if (!await jobs.HoldsLeaseAsync(db, Lease(fence), lockForCommit: true, ct))
        {
            return CalendarWriteResult.LeaseLost;
        }
        if (connection != await ReadConnectionAsync(db, connection.Alias, ct))
        {
            return CalendarWriteResult.ConnectionChanged;
        }
        var settings = await FindSettingsAsync(db, connection.Alias, ct) ?? AddSettings(db, connection.Alias);
        settings.SyncedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await db.Database.CommitTransactionAsync(ct);
        return CalendarWriteResult.Saved;
    }

    public async Task InvalidateCacheAsync(CalendarConnection connection, CancellationToken ct)
    {
        await using var db = await OpenLockedAsync(ct);
        if (connection == await ReadConnectionAsync(db, connection.Alias, ct))
        {
            await accounts.InvalidateCacheAsync(db, connection.Alias, ct);
            await db.Database.CommitTransactionAsync(ct);
        }
    }

    public async Task<CalendarWriteResult> SavePlanAsync(CalendarSealedPlan plan, IReadOnlyCollection<CalendarConnection> connections,
        CalendarJobFence fence, CancellationToken ct)
    {
        await using var db = await OpenLockedAsync(ct);
        if (!await jobs.HoldsLeaseAsync(db, Lease(fence), lockForCommit: true, ct))
        {
            return CalendarWriteResult.LeaseLost;
        }
        if (!await AreCurrentAsync(db, connections, ct))
        {
            return CalendarWriteResult.ConnectionChanged;
        }

        var row = await db.CalendarPlans.SingleOrDefaultAsync(p => p.PreviewId == plan.PreviewId, ct);
        if (row is null)
        {
            db.CalendarPlans.Add(new CalendarPlanRow { OwnerId = plan.OwnerId, PreviewId = plan.PreviewId,
                ConnectionAlias = plan.ConnectionAlias, Expires = plan.Expires, ProtectedPlan = plan.ProtectedPlan });
        }
        else
        {
            row.Expires = plan.Expires;
            row.ProtectedPlan = plan.ProtectedPlan;
        }
        await db.SaveChangesAsync(ct);
        await db.Database.CommitTransactionAsync(ct);
        return CalendarWriteResult.Saved;
    }

    public async Task<CalendarSealedPlan?> ReadCompletedPlanAsync(Guid previewId, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return await ReadCompletedPlanAsync(db, previewId, jobs, ct);
    }

    internal static async Task<CalendarSealedPlan?> ReadCompletedPlanAsync(TayOsDbContextBase db, Guid previewId, IJobStateStore jobs,
        CancellationToken ct)
    {
        var row = await db.CalendarPlans.AsNoTracking().SingleOrDefaultAsync(p => p.PreviewId == previewId, ct);
        return row is null || !await jobs.IsCompletedAsync(db, previewId, CalendarJobKinds.PreviewCalendarChanges, row.ConnectionAlias, ct)
            ? null : new(row.OwnerId, row.PreviewId, row.ConnectionAlias, row.Expires, row.ProtectedPlan);
    }

    public async Task<CalendarWriteHold> HoldWriteAsync(IReadOnlyCollection<CalendarConnection> connections, CalendarJobFence fence,
        CancellationToken ct)
    {
        var db = await OpenLockedAsync(ct);
        try
        {
            var result = !await jobs.HoldsLeaseAsync(db, Lease(fence), lockForCommit: false, ct) ? CalendarWriteResult.LeaseLost
                : !await AreCurrentAsync(db, connections, ct) ? CalendarWriteResult.ConnectionChanged
                : CalendarWriteResult.Saved;
            return new(result, db.DisposeAsync);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private async Task<TayOsDbContextBase> OpenLockedAsync(CancellationToken ct)
    {
        var db = await OpenAsync(ct);
        try
        {
            await db.Database.BeginTransactionAsync(ct);
            await db.LockOwnerAsync(ct);
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private static JobLease Lease(CalendarJobFence fence) => new(fence.OwnerId, fence.JobId, fence.LeaseToken);

    private static IQueryable<ConnectedAccountState> WithCalendar(IConnectedAccountState accounts, TayOsDbContextBase db) =>
        accounts.Query(db).Where(account => ConnectedAccountState.HasAccess(account.AccessIds, CalendarAccountAccess.ReadId));

    private static Task<CalendarSettingsRow?> FindSettingsAsync(TayOsDbContextBase db, string alias, CancellationToken ct) =>
        db.CalendarSettings.SingleOrDefaultAsync(row => row.ConnectionAlias == alias, ct);

    private static CalendarSettingsRow AddSettings(TayOsDbContextBase db, string alias) =>
        db.CalendarSettings.Add(new CalendarSettingsRow { OwnerId = db.CurrentOwnerId!.Value, ConnectionAlias = alias }).Entity;

    private static HashSet<string> ParseExcluded(string? json) => json is null ? [] :
        JsonSerializer.Deserialize<HashSet<string>>(json) ?? throw new JsonException("The stored calendar selection is invalid.");

    private static Dictionary<string, Guid> ReadSelectionRevisions(string? json) => json is null ? [] :
        JsonSerializer.Deserialize<Dictionary<string, Guid>>(json) ?? throw new JsonException("The calendar selection revisions are invalid.");
}
