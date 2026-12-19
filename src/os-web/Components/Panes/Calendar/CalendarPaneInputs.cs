using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Services;

namespace TayOs.Components.Panes.Calendar;

internal static class CalendarPaneInputs
{
    internal static IServiceCollection AddCalendarPaneInputs(this IServiceCollection services)
    {
        services.TryAddSingleton<CalendarAgendaCache>();
        services.TryAddScoped<ICalendarPaneSource, CalendarPaneSource>();
        return services;
    }

    private sealed class CalendarPaneSource(CalendarStore store, CalendarAgendaCache agenda, TimeProvider clock,
        ICurrentUser currentUser, IServiceProvider services) : ICalendarPaneSource
    {
        // Durable settings come from PostgreSQL; events only from the shared cache, so a miss reads as null.
        public async Task<CalendarAccount[]> ReadAsync(CancellationToken ct)
        {
            var connections = await store.ReadAsync(ct);
            var accounts = new CalendarAccount[connections.Length];
            for (var i = 0; i < connections.Length; i++)
            {
                var connection = connections[i];
                var snapshot = await agenda.ReadAsync(Scope(connection), ct);
                var now = clock.GetUtcNow();
                var due = connection.SyncedAt is { } synced
                    && (snapshot is null || now - synced >= CalendarAgendaCache.RefreshInterval);
                accounts[i] = new(connection.Id, connection.Name, snapshot, connection.Excluded, connection.SyncedAt)
                {
                    RefreshKey = due ? CalendarAgendaCache.RefreshKey(connection.Id, connection.CacheGeneration, now) : null,
                    SupportsChanges = SupportsChanges(connection.Provider)
                };
            }
            return accounts;
        }

        public async Task<bool> SetIncludedAsync(string alias, string calendarId, bool included, CancellationToken ct)
        {
            var connection = (await store.ReadAsync(ct)).SingleOrDefault(c => c.Id == alias);
            var snapshot = connection is null ? null : await agenda.ReadAsync(Scope(connection), ct);
            return snapshot?.Calendars.Any(c => c.Id == calendarId) == true
                && await store.SetIncludedAsync(alias, calendarId, included, ct);
        }

        // The Calendar pane offers changes for providers that support calendar writes. Each change job still checks that
        // the account's grant allows them.
        private bool SupportsChanges(string provider) =>
            services.GetKeyedService<IAccountProvider>(provider)?.SupportedFeatures.Contains(typeof(ICalendarWriteFeature)) == true;

        private CacheScope Scope(CalendarSettings connection) =>
            CacheScope.Connection(currentUser.User.Id, connection.Id, connection.CacheGeneration);
    }
}
