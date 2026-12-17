using TayOs.Services;

namespace TayOs.Components.Panes;

public interface ICalendarPaneSource
{
    Task<CalendarAccount[]> ReadAsync(Guid ownerId, CancellationToken ct);
    Task<bool> SetIncludedAsync(Guid ownerId, string alias, string calendarId, bool included, CancellationToken ct);
}
