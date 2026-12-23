using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Services;

namespace TayOs.Components.Panes.Calendar;

internal static class CalendarPaneInputs
{
    internal static IServiceCollection AddCalendarPaneInputs(this IServiceCollection services)
    {
        services.TryAddScoped<ICalendarPaneSource, CalendarPaneSource>();
        return services.AddConnectedAccountAccessGaps();
    }

    // Calendar and Today share this adapter; neither needs the module's internal types.
    private sealed class CalendarPaneSource(ICalendarAgenda agenda, IConnectedAccountAccessGaps gaps) : ICalendarPaneSource
    {
        public Task<CalendarAccount[]> ReadAsync(CancellationToken ct) => agenda.ReadAsync(ct);

        public async Task<IReadOnlyList<PaneAccessGap>> ReadMissingReadAccessAsync(CancellationToken ct) =>
            [.. (await gaps.ReadMissingAsync(ConnectedAccountAccess.CalendarRead, ct))
                .Select(gap => new PaneAccessGap(gap.Alias, gap.DisplayName, gap.Access))];

        public Task<bool> SetIncludedAsync(string alias, string calendarId, bool included, CancellationToken ct) =>
            agenda.SetIncludedAsync(alias, calendarId, included, ct);
    }
}
