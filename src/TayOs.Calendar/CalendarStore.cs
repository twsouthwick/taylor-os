using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Calendar;

internal enum CalendarWriteResult { Saved, LeaseLost, ConnectionChanged }

internal sealed record CalendarSettings(ConnectedAccountState Account, HashSet<string> Excluded, DateTimeOffset? SyncedAt)
{
    internal string? AgentSelectionRevisions { get; init; }
}

internal sealed class CalendarStore(ITayOsUser user, IConnectedAccountState accounts,
    IJobStateStore jobs, TimeProvider clock)
{
    internal Task<TayOsDbContextBase> OpenAsync(CancellationToken ct) => user.Data.CreateDbContextAsync(ct);

    internal async Task<CalendarSettings[]> ReadAsync(CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return await ReadSettingsAsync(db, WithCalendar(accounts, db), ct);
    }

    internal async Task<CalendarSettings?> ReadAsync(string alias, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return (await ReadSettingsAsync(db, WithCalendar(accounts, db).Where(account => account.Alias == alias), ct)).SingleOrDefault();
    }

    internal async Task<string[]> ReadProviderBackedAliasesAsync(string[] providers, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return await WithCalendar(accounts, db).Where(account => providers.Contains(account.Provider))
            .Select(account => account.Alias).ToArrayAsync(ct);
    }

    private static async Task<CalendarSettings[]> ReadSettingsAsync(TayOsDbContextBase db,
        IQueryable<ConnectedAccountState> accounts, CancellationToken ct)
    {
        var rows = await accounts
            .OrderBy(account => account.DisplayName).ThenBy(account => account.Alias)
            .LeftJoin(db.CalendarSettings.AsNoTracking(), account => account.Alias, settings => settings.ConnectionAlias,
                (account, settings) => new { Account = account, Settings = settings })
            .ToArrayAsync(ct);
        return rows.Select(row => new CalendarSettings(row.Account, ParseExcluded(row.Settings?.ExcludedCalendarIds),
            row.Settings?.SyncedAt) { AgentSelectionRevisions = row.Settings?.AgentSelectionRevisions }).ToArray();
    }

    internal async Task<CalendarConnection?> ReadConnectionAsync(string alias, CancellationToken ct)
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

    internal Task<bool> IsCurrentAsync(TayOsDbContextBase db, CalendarChangePlan plan, CancellationToken ct) =>
        IsCurrentAsync(accounts, db, plan, ct);

    internal static async Task<bool> IsCurrentAsync(IConnectedAccountState accounts, TayOsDbContextBase db,
        CalendarChangePlan plan, CancellationToken ct) =>
        plan.Destination == await ReadConnectionAsync(accounts, db, plan.Destination.Alias, ct)
        && (plan.Source is null || plan.Source == await ReadConnectionAsync(accounts, db, plan.Source.Alias, ct));

    internal async Task<bool> SetIncludedAsync(CalendarConnection connection, string calendarId, bool included, CancellationToken ct)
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

    internal async Task<CalendarWriteResult> MarkSyncedAsync(JobLease lease, CalendarConnection connection, CancellationToken ct)
    {
        await using var db = await OpenLockedAsync(ct);
        if (!await jobs.HoldsLeaseAsync(db, lease, lockForCommit: true, ct))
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

    internal async Task InvalidateCacheAsync(CalendarConnection connection, CancellationToken ct)
    {
        await using var db = await OpenLockedAsync(ct);
        if (connection == await ReadConnectionAsync(db, connection.Alias, ct))
        {
            await accounts.InvalidateCacheAsync(db, connection.Alias, ct);
            await db.Database.CommitTransactionAsync(ct);
        }
    }

    internal async Task<TayOsDbContextBase> OpenLockedAsync(CancellationToken ct)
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

    private static IQueryable<ConnectedAccountState> WithCalendar(IConnectedAccountState accounts, TayOsDbContextBase db) =>
        accounts.Query(db).Where(account => (account.Access & ConnectedAccountAccess.CalendarRead) != 0);

    private static Task<CalendarSettingsRow?> FindSettingsAsync(TayOsDbContextBase db, string alias, CancellationToken ct) =>
        db.CalendarSettings.SingleOrDefaultAsync(row => row.ConnectionAlias == alias, ct);

    private static CalendarSettingsRow AddSettings(TayOsDbContextBase db, string alias) =>
        db.CalendarSettings.Add(new CalendarSettingsRow { OwnerId = db.CurrentOwnerId!.Value, ConnectionAlias = alias }).Entity;

    private static HashSet<string> ParseExcluded(string? json) => json is null ? [] :
        JsonSerializer.Deserialize<HashSet<string>>(json) ?? throw new JsonException("The stored calendar selection is invalid.");

    internal static Dictionary<string, Guid> ReadSelectionRevisions(string? json) => json is null ? [] :
        JsonSerializer.Deserialize<Dictionary<string, Guid>>(json) ?? throw new JsonException("The calendar selection revisions are invalid.");
}
