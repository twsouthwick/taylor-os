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
    private sealed class CalendarPaneSource(ICalendarAgenda agenda) : ICalendarPaneSource
    {
        public Task<CalendarAccount[]> ReadAsync(CancellationToken ct) => agenda.ReadAsync(ct);

        public Task<bool> SetIncludedAsync(string alias, string calendarId, bool included, CancellationToken ct) =>
            agenda.SetIncludedAsync(alias, calendarId, included, ct);
    }
}
