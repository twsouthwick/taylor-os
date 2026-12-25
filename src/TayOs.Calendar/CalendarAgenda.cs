using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Calendar;

internal sealed class CalendarAgenda(CalendarStore store, CalendarAgendaCache cache, TimeProvider clock,
    ITayOsUser user, IOwnerChangePublisher changes, IJobStateStore jobs,
    IEnumerable<AccountProviderDefinition> providers) : ICalendarAgenda
{
    public async Task<IReadOnlySet<string>> ReadUnsuccessfulSyncsAsync(CancellationToken ct) =>
        (await jobs.ReadLatestTerminalStatusesAsync(CalendarJobs.Sync, ct))
            .Where(job => job.Status != WorkItemStatus.Completed)
            .Select(job => job.ConnectionAlias).OfType<string>().ToHashSet(StringComparer.Ordinal);

    public Task<CalendarAccount[]> ReadAsync(CancellationToken ct) => ReadAsync(null, ct);

    // Saved editions can outlive local capabilities. Require a registered provider-backed account.
    internal Task<CalendarAccount[]> ReadForPaperAsync(CancellationToken ct) =>
        ReadAsync(providers.Select(provider => provider.Kind.Id).ToArray(), ct);

    private async Task<CalendarAccount[]> ReadAsync(string[]? providerIds, CancellationToken ct)
    {
        var settings = await store.ReadAsync(providerIds, ct);
        var accounts = new CalendarAccount[settings.Length];
        for (var i = 0; i < settings.Length; i++)
        {
            var (account, excluded, syncedAt) = settings[i];
            var snapshot = await cache.ReadAsync(account.Alias, account.CacheGeneration, ct);
            var now = clock.GetUtcNow();
            var due = syncedAt is { } synced && (snapshot is null || now - synced >= CalendarAgendaCache.RefreshInterval);
            accounts[i] = new(account.Alias, account.DisplayName, snapshot, excluded, syncedAt)
            {
                RefreshKey = due ? CalendarAgendaCache.RefreshKey(account.Alias, account.CacheGeneration, now) : null,
                SupportsChanges = (await user.ReadAccountAsync(account.Alias, ct))?.Features.Get<ICalendarWriteFeature>() is not null
            };
        }
        return accounts;
    }

    public async Task<CalendarReadSelection?> ReadIncludedCalendarAsync(string alias, string calendarId, CancellationToken ct)
    {
        var settings = await store.ReadAsync(alias, ct);
        if (settings is null || settings.Excluded.Contains(calendarId))
        {
            return null;
        }
        var snapshot = await cache.ReadAsync(alias, settings.Account.CacheGeneration, ct);
        return snapshot?.Calendars.SingleOrDefault(calendar => calendar.Id == calendarId) is { } calendar
            ? new(calendar, CalendarStore.ReadSelectionRevisions(settings.AgentSelectionRevisions).GetValueOrDefault(calendarId))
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

internal static class CalendarAgendaRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddCalendarAgenda()
        {
            // Existing pane, Paper and agent tool consumers still take the agenda from their scope.
            builder.Builder.Services.TryAddScoped(provider => provider.GetRequiredService<ITayOsUser>().CalendarAgenda);
            return builder;
        }
    }
}
