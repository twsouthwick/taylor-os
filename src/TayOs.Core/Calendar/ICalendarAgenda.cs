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

/// <summary>The opened user's included calendars that an agent may be authorized to read.</summary>
public interface ICalendarAgentScope
{
    Task<IReadOnlyList<CalendarAgentOption>> ListAsync(CancellationToken ct);
    Task<CalendarAgentGrant?> ResolveAsync(string alias, string calendarId, CancellationToken ct);
}

public sealed record CalendarAgentOption(string Alias, string CalendarId, string Label);

/// <summary>The connection revision and the independent calendar inclusion revision.</summary>
public sealed record CalendarAgentGrant(Guid Revision, Guid SelectionRevision);

public static class UserCalendarExtensions
{
    extension(ITayOsUser user)
    {
        public ICalendarAgenda CalendarAgenda => user.Features.Get<ICalendarAgenda>()
            ?? throw new InvalidOperationException("The Taylor OS user wasn't opened with a Calendar agenda.");

        public ICalendarAgentScope CalendarAgentScope => user.Features.Get<ICalendarAgentScope>()
            ?? throw new InvalidOperationException("The Taylor OS user wasn't opened with a Calendar agent scope.");
    }
}
