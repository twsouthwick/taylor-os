using TayOs.Services;

namespace TayOs.Calendar;

/// <summary>The current owner's saved calendar settings and cached agenda. Reading never calls a provider.</summary>
public interface ICalendarAgenda
{
    Task<CalendarAccount[]> ReadAsync(CancellationToken ct);
    Task<ProviderCalendar?> ReadIncludedCalendarAsync(string alias, string calendarId, CancellationToken ct);
    Task<bool> SetIncludedAsync(string alias, string calendarId, bool included, CancellationToken ct);
}
