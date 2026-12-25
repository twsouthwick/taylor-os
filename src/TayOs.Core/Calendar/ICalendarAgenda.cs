using TayOs.Services;

namespace TayOs.Calendar;

/// <summary>The current owner's saved calendar settings and cached agenda. Reading never calls a provider.</summary>
public interface ICalendarAgenda
{
    Task<CalendarAccount[]> ReadAsync(CancellationToken ct);
    Task<IReadOnlySet<string>> ReadUnsuccessfulSyncsAsync(CancellationToken ct);
    Task<CalendarReadSelection?> ReadIncludedCalendarAsync(string alias, string calendarId, CancellationToken ct);
    Task<bool> SetIncludedAsync(string alias, string calendarId, bool included, CancellationToken ct);
}

/// <summary>The selected saved calendar and its inclusion revision, which changes when the owner excludes it.</summary>
public sealed record CalendarReadSelection(ProviderCalendar Calendar, Guid Revision);
