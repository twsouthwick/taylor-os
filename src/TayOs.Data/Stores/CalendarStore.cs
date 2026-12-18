using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services;

internal enum CalendarWriteResult { Saved, LeaseLost, ConnectionChanged, GrantChanged }

internal interface ICalendarSyncStore
{
    Task<CalendarWriteResult> SaveSnapshotAsync(JobLease lease, MailboxGrant original,
        CalendarSnapshot snapshot, CancellationToken ct);
    Task<CalendarWriteResult> SaveRefreshedGrantAsync(JobLease lease, MailboxGrant original,
        DelegatedTokens tokens, CancellationToken ct);
}

internal sealed class CalendarStore(OwnerScopedDbContextFactory contexts, IDataProtectionProvider protection, TimeProvider clock)
    : ICalendarSyncStore
{
    public async Task<CalendarAccount[]> ReadAsync(Guid ownerId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        var accounts = await Outlook(db).AsNoTracking().OrderBy(a => a.Mailbox.DisplayName).ThenBy(a => a.ConnectionId)
            .Select(a => new { a.ConnectionId, a.Mailbox.DisplayName, a.CalendarSnapshot, a.ExcludedCalendarIds, a.CalendarSyncedAt })
            .ToArrayAsync(ct);
        return accounts.Select(a => new CalendarAccount(a.ConnectionId, a.DisplayName!,
            ParseSnapshot(a.CalendarSnapshot), ParseExcluded(a.ExcludedCalendarIds), a.CalendarSyncedAt)).ToArray();
    }

    public async Task<bool> SetIncludedAsync(Guid ownerId, string alias, string calendarId, bool included, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, ct);
        var account = await Outlook(db).SingleOrDefaultAsync(a => a.ConnectionId == alias, ct);
        if (account is null || ParseSnapshot(account.CalendarSnapshot)?.Calendars.Any(c => c.Id == calendarId) != true)
        {
            return false;
        }
        var excluded = ParseExcluded(account.ExcludedCalendarIds);
        if (included ? excluded.Remove(calendarId) : excluded.Add(calendarId))
        {
            account.ExcludedCalendarIds = JsonSerializer.Serialize(excluded);
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return true;
    }

    public Task<CalendarWriteResult> SaveSnapshotAsync(JobLease lease, MailboxGrant original,
        CalendarSnapshot snapshot, CancellationToken ct) =>
        SaveAsync(lease, original, current =>
        {
            current.CalendarSnapshot = JsonSerializer.Serialize(snapshot);
            current.CalendarSyncedAt = clock.GetUtcNow();
            return CalendarWriteResult.Saved;
        }, ct);

    public Task<CalendarWriteResult> SaveRefreshedGrantAsync(JobLease lease, MailboxGrant original,
        DelegatedTokens tokens, CancellationToken ct) =>
        SaveAsync(lease, original, current =>
        {
            if (!current.ProtectedTokens.AsSpan().SequenceEqual(original.ProtectedTokens))
            {
                return CalendarWriteResult.GrantChanged;
            }
            current.ProtectedTokens = ConnectedAccountStore.TokenProtector(protection, lease.OwnerId, original.Provider,
                original.ProviderAccountId).Protect(JsonSerializer.SerializeToUtf8Bytes(tokens));
            return CalendarWriteResult.Saved;
        }, ct);

    private async Task<CalendarWriteResult> SaveAsync(JobLease lease, MailboxGrant original,
        Func<ConnectedAccount, CalendarWriteResult> change, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(lease.OwnerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, lease.OwnerId, ct);
        if (await lease.LockAsync(db, ct) != JobLeaseState.Held)
        {
            return CalendarWriteResult.LeaseLost;
        }
        var current = await Outlook(db).SingleOrDefaultAsync(a => a.ConnectionId == original.ConnectionId, ct);
        if (current is null || current.Revision != original.Revision)
        {
            return CalendarWriteResult.ConnectionChanged;
        }
        var result = change(current);
        if (result == CalendarWriteResult.Saved)
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        return result;
    }

    private static IQueryable<ConnectedAccount> Outlook(TayOsDbContext db) =>
        db.ConnectedAccounts.Where(a => a.Provider == ConnectedAccountProviders.Graph);

    private static CalendarSnapshot? ParseSnapshot(string? json) =>
        json is null ? null : JsonSerializer.Deserialize<CalendarSnapshot>(json)
            ?? throw new JsonException("The stored calendar snapshot is invalid.");

    private static HashSet<string> ParseExcluded(string? json) => json is null ? [] :
        JsonSerializer.Deserialize<HashSet<string>>(json) ?? throw new JsonException("The stored calendar selection is invalid.");
}
