using System.Text.Json;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Calendar;

/// <summary>The exact changes a calendar preview found, for the owner to review before anything is written.</summary>
public sealed record CalendarChangeSet(string DestinationName, string? SourceName,
    CalendarChange[] Actions, string[] Notes);

/// <summary>One reviewed calendar change. The provider-specific fields let the apply step check nothing changed since the preview.</summary>
public sealed record CalendarChange(string Key, string Label, string Title, string Details,
    string? EventId = null, string? ETag = null, JsonElement? Body = null,
    string? MasterKey = null, string? MasterId = null, string? Slot = null, string? Zone = null,
    string? ExpectedTag = null, bool Series = false);

/// <summary>
/// Reads the account's calendars and their events in a window with read-only requests. A rejected token is refreshed once
/// and the read retried; an unreadable token or calendar response fails as unreadable calendar data, not as a revoked grant.
/// </summary>
public interface ICalendarReadFeature
{
    Task<ProviderCalendar[]> ReadCalendarsAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken ct);
}

/// <summary>
/// Previews and applies reviewed calendar changes. Bound only where the provider supports calendar writes (Outlook today)
/// and the account's calendar grant includes them. Feature presence is a snapshot: each write still runs the caller's guard.
/// </summary>
public interface ICalendarWriteFeature
{
    /// <summary>
    /// Reads the destination calendar, and for an import the <paramref name="source"/> account's calendar, and returns the
    /// exact changes. It only issues reads. <paramref name="source"/> is null for a clear and may be this feature.
    /// </summary>
    Task<CalendarChangeSet> PreviewAsync(CalendarChangeRequest request, ICalendarWriteFeature? source, CancellationToken ct);

    /// <summary>
    /// Applies one reviewed change. <paramref name="beforeWrite"/> runs just before the write is sent and its result is held
    /// until the provider answers. A write is sent once and never retried.
    /// </summary>
    /// <returns>The created event's ID, or null when the change didn't create one.</returns>
    Task<string?> ApplyAsync(CalendarSelection destination, CalendarChange change, IReadOnlyDictionary<string, string> created,
        Func<CancellationToken, Task<IAsyncDisposable>> beforeWrite, CancellationToken ct);
}
