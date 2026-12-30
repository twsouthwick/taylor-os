using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Calendar;

internal sealed class CalendarAgenda(ICalendarStore store, CalendarAgendaCache cache, TimeProvider clock,
    ITayOsUser user, IOwnerChangePublisher changes, IEnumerable<AccountProviderDefinition> providers) : ICalendarAgenda
{
    public async Task<IReadOnlySet<string>> ReadUnsuccessfulSyncsAsync(CancellationToken ct) =>
        (await user.JobStates.ReadLatestTerminalStatusesAsync(CalendarJobs.Sync, ct))
            .Where(job => job.Status != WorkItemStatus.Completed)
            .Select(job => job.ConnectionAlias).OfType<string>().ToHashSet(StringComparer.Ordinal);

    public Task<CalendarAccount[]> ReadAsync(CancellationToken ct) => ReadAsync(null, ct);

    // Saved editions can outlive local capabilities. Require a registered provider-backed account.
    internal Task<CalendarAccount[]> ReadForPaperAsync(CancellationToken ct) =>
        ReadAsync(providers.Select(provider => provider.Kind.Id).ToArray(), ct);

    private async Task<CalendarAccount[]> ReadAsync(IReadOnlyCollection<string>? providerIds, CancellationToken ct)
    {
        var settings = await store.ReadSettingsAsync(providerIds, ct);
        var accounts = new CalendarAccount[settings.Count];
        for (var i = 0; i < settings.Count; i++)
        {
            var (connection, displayName, _, excluded, _, syncedAt) = settings[i];
            var snapshot = await cache.ReadAsync(connection.Alias, connection.Generation, ct);
            var account = await user.ReadAccountAsync(connection.Alias, ct);
            var canRefresh = account?.Features.Get<ICalendarReadFeature>() is not null;
            var now = clock.GetUtcNow();
            var due = canRefresh && syncedAt is { } synced && (snapshot is null || now - synced >= CalendarAgendaCache.RefreshInterval);
            accounts[i] = new(connection.Alias, displayName, snapshot, [.. excluded], syncedAt)
            {
                CanRefresh = canRefresh,
                RefreshKey = due ? CalendarAgendaCache.RefreshKey(connection.Alias, connection.Generation, now) : null,
                SupportsChanges = account?.Features.Get<ICalendarWriteFeature>() is not null
            };
        }
        return accounts;
    }

    public async Task<CalendarReadSelection?> ReadIncludedCalendarAsync(string alias, string calendarId, CancellationToken ct)
    {
        var settings = await store.ReadSettingsAsync(alias, ct);
        if (settings is null || settings.Excluded.Contains(calendarId))
        {
            return null;
        }
        var snapshot = await cache.ReadAsync(alias, settings.Connection.Generation, ct);
        return snapshot?.Calendars.SingleOrDefault(calendar => calendar.Id == calendarId) is { } calendar
            ? new(calendar, settings.SelectionRevisions.GetValueOrDefault(calendarId))
            : null;
    }

    public async Task<bool> SetIncludedAsync(string alias, string calendarId, bool included, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(calendarId) || calendarId.Length > 1024
            || await store.ReadConnectionAsync(alias, ct) is not { } connection)
        {
            return false;
        }
        var snapshot = await cache.ReadAsync(alias, connection.Generation, ct);
        if (snapshot?.Calendars.Any(calendar => calendar.Id == calendarId) != true
            || !await store.SetIncludedAsync(connection, calendarId, included, ct))
        {
            return false;
        }
        changes.Publish(user.Id, CalendarTopics.Calendar(alias));
        return true;
    }
}
