using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Services;

namespace TayOs.Components.Panes.Calendar;

internal static class CalendarPaneInputs
{
    internal static IServiceCollection AddCalendarPaneInputs(this IServiceCollection services)
    {
        services.TryAddScoped<ICalendarPaneSource, CalendarPaneSource>();
        return services;
    }

    // Calendar and Today share this adapter; neither needs the module's internal types.
    private sealed class CalendarPaneSource(ICalendarAgenda agenda, ITayOsUser user, ConnectedAccountScopes scopes,
        ConnectedAccountSettings settings) : ICalendarPaneSource
    {
        public Task<CalendarAccount[]> ReadAsync(CancellationToken ct) => agenda.ReadAsync(ct);

        public async Task<IReadOnlyList<PaneAccessGap>> ReadMissingReadAccessAsync(CancellationToken ct) =>
            [.. (await user.Accounts.ListAsync(ct))
                .Where(account => !account.Access.HasFlag(ConnectedAccountAccess.CalendarRead)
                    && settings.Find(account.Provider) is not null
                    && scopes.Supported(account.Provider).HasFlag(ConnectedAccountAccess.CalendarRead))
                .Select(account => new PaneAccessGap(account.Alias, account.DisplayName, ConnectedAccountAccess.CalendarRead))];

        public Task<bool> SetIncludedAsync(string alias, string calendarId, bool included, CancellationToken ct) =>
            agenda.SetIncludedAsync(alias, calendarId, included, ct);
    }
}
