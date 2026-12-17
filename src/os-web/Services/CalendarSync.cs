using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

internal sealed record CalendarAccount(string Id, string Name, CalendarSnapshot? Snapshot,
    HashSet<string> Excluded, DateTimeOffset? SyncedAt)
{
    public CalendarSnapshot? Included => Snapshot is null ? null : Snapshot with
    {
        Calendars = Snapshot.Calendars.Where(c => !Excluded.Contains(c.Id)).ToArray()
    };
}

internal sealed class CalendarStore(OwnerScopedDbContextFactory contexts)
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

    internal static IQueryable<ConnectedAccount> Outlook(TayOsDbContext db) =>
        db.ConnectedAccounts.Where(a => a.Provider == ConnectedAccountSettings.Graph);

    private static CalendarSnapshot? ParseSnapshot(string? json) =>
        json is null ? null : JsonSerializer.Deserialize<CalendarSnapshot>(json)
            ?? throw new JsonException("The stored calendar snapshot is invalid.");

    private static HashSet<string> ParseExcluded(string? json) => json is null ? [] :
        JsonSerializer.Deserialize<HashSet<string>>(json) ?? throw new JsonException("The stored calendar selection is invalid.");
}

internal sealed class SyncCalendarJobHandler(OwnerScopedDbContextFactory contexts, ConnectedAccountStore accounts,
    IOutlookCalendarProvider provider, TimeProvider clock, ILogger<SyncCalendarJobHandler> logger)
    : IJobHandler<DashboardJobPayload>
{
    public static void Register(IServiceCollection services)
    {
        services.AddSingleton<CalendarStore>();
        services.AddHttpClient<IOutlookCalendarProvider, GraphCalendarProvider>(client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();
        services.AddScoped<SyncCalendarJobHandler>();
        services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, SyncCalendarJobHandler>(JobKind.SyncCalendar, replaySafe: true));
    }

    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken ct)
    {
        try
        {
            var alias = execution.ConnectionAlias ?? throw ConnectionChanged();
            var account = await accounts.GetGrantAsync(execution.OwnerId, alias, ct);
            if (account?.Provider != ConnectedAccountSettings.Graph)
            {
                throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
            }
            var mailbox = new EmailMailbox(execution.OwnerId, account.ProviderAccountId);
            var grant = account.Tokens;
            var grantWasRefreshed = grant.ExpiresAtUtc <= clock.GetUtcNow().AddMinutes(1);
            if (grantWasRefreshed)
            {
                grant = await RefreshGrantAsync();
            }

            // Pad the UTC window for the viewer's zone and modest staleness between refreshes.
            var utcDay = new DateTimeOffset(clock.GetUtcNow().UtcDateTime.Date, TimeSpan.Zero);
            var from = utcDay.AddDays(-2);
            var until = utcDay.AddDays(9);
            OutlookCalendar[] calendars;
            try
            {
                calendars = await provider.ReadCalendarsAsync(mailbox, grant, from, until, ct);
            }
            catch (EmailProviderException ex) when (ex.Failure == EmailProviderFailure.ReconnectRequired && !grantWasRefreshed)
            {
                grant = await RefreshGrantAsync();
                calendars = await provider.ReadCalendarsAsync(mailbox, grant, from, until, ct);
            }

            var snapshot = JsonSerializer.Serialize(new CalendarSnapshot(from, until, calendars));
            await SaveAsync(execution, account, current =>
            {
                current.CalendarSnapshot = snapshot;
                current.CalendarSyncedAt = clock.GetUtcNow();
            }, ct);
            return new(new([], [], 1, 0), "Outlook calendars refreshed.");

            async Task<DelegatedTokens> RefreshGrantAsync()
            {
                var refreshed = await provider.RefreshGrantAsync(mailbox, grant, ct);
                var protector = accounts.TokenProtector(execution.OwnerId, account.Provider, account.ProviderAccountId);
                var ciphertext = protector.Protect(JsonSerializer.SerializeToUtf8Bytes(refreshed));
                await SaveAsync(execution, account, current =>
                {
                    if (!current.ProtectedTokens.AsSpan().SequenceEqual(account.ProtectedTokens))
                    {
                        throw new TransientJobException("The Outlook grant was refreshed by another job. Calendar refresh will retry.",
                            "calendar_grant_changed");
                    }
                    current.ProtectedTokens = ciphertext;
                }, ct);
                return refreshed;
            }
        }
        catch (EmailProviderException ex) when (ex.Failure == EmailProviderFailure.ReconnectRequired)
        {
            throw new JobReconnectException("Reconnect Outlook before refreshing calendars.", "calendar_reconnect");
        }
        catch (EmailProviderException ex) when (ex.Failure == EmailProviderFailure.Throttled)
        {
            throw new TransientJobException("Outlook is throttling calendar refresh. Saved events were kept.", "calendar_throttled");
        }
        catch (Exception ex) when (ex is EmailProviderException or HttpRequestException or JsonException
            || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Outlook calendar refresh failed ({FailureType}).", ex.GetType().Name);
            throw new TransientJobException("Outlook calendars could not be refreshed. Saved events were kept.", "calendar_unavailable");
        }
    }

    private async Task SaveAsync(JobExecution execution, MailboxGrant original, Action<ConnectedAccount> change, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(execution.OwnerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, execution.OwnerId, ct);
        if (await execution.LockLeaseAsync(db, ct) != JobLeaseState.Held)
        {
            throw new OperationCanceledException("The calendar refresh was cancelled or its lease was lost.", ct);
        }
        var current = await CalendarStore.Outlook(db).SingleOrDefaultAsync(a => a.ConnectionId == original.ConnectionId, ct);
        if (current is null || current.Revision != original.Revision)
        {
            throw ConnectionChanged();
        }
        change(current);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private static JobFailedException ConnectionChanged() =>
        new("calendar_connection_changed", "The Outlook connection changed. Queue a new calendar refresh.");
}
