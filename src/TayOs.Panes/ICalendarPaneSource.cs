using TayOs.Services;

namespace TayOs.Components.Panes;

public interface ICalendarPaneSource
{
    Task<CalendarAccount[]> ReadAsync(CancellationToken ct);
    Task<bool> SetIncludedAsync(string alias, string calendarId, bool included, CancellationToken ct);
}
