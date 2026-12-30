namespace TayOs.Services;

public sealed record CalendarEvent(string Id, string? MeetingId, string Title,
    DateTimeOffset Start, DateTimeOffset End, DateOnly? AllDayStart, DateOnly? AllDayEnd,
    string Availability, string Response, bool IsCancelled)
{
    public bool HasUnknownAllDayDates { get; init; }
    public bool IsFloating { get; init; }
    /// <summary>Nominal days in a floating duration. The remaining time is exact; null means the end is a wall time.</summary>
    public int? FloatingDurationDays { get; init; }
    public string? WebLink { get; init; }

    /// <summary>The provider's display text for where the event takes place, or null when it has none.</summary>
    public string? Location { get; init; }

    public bool BlocksTime => !IsCancelled && AllDayStart is null && !HasUnknownAllDayDates && End > Start
        && !string.Equals(Availability, "free", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(Response, "declined", StringComparison.OrdinalIgnoreCase);

    /// <summary>Resolve a floating event's wall-clock times in the viewer's zone.</summary>
    public CalendarEvent ResolveFloating(TimeZoneInfo zone)
    {
        if (!IsFloating) return this;

        var start = Resolve(Start.DateTime, zone);
        var end = FloatingDurationDays is { } days
            ? (days == 0 ? start : Resolve(Start.DateTime.AddDays(days), zone)) + (End - Start - TimeSpan.FromDays(days))
            : Resolve(End.DateTime, zone);
        return this with { Start = start, End = end, IsFloating = false, FloatingDurationDays = null };
    }

    private static DateTimeOffset Resolve(DateTime wall, TimeZoneInfo zone)
    {
        var before = wall;
        while (zone.IsInvalidTime(before)) before = before.AddMinutes(-1);
        var offset = zone.IsAmbiguousTime(before) ? zone.GetAmbiguousTimeOffsets(before).Max() : zone.GetUtcOffset(before);
        return new DateTimeOffset(wall, offset);
    }
}

public sealed record ProviderCalendar(string Id, string Name, CalendarEvent[] Events);
public sealed record CalendarSnapshot(DateTimeOffset From, DateTimeOffset Until, ProviderCalendar[] Calendars);

public sealed record CalendarAccount(string Id, string Name, CalendarSnapshot? Snapshot,
    HashSet<string> Excluded, DateTimeOffset? SyncedAt)
{
    /// <summary>
    /// Set when a background refresh is due: the cached agenda is missing after an earlier refresh, or older than
    /// the refresh interval. It is the refresh's request ID, shared by every Today tab for the same connection
    /// generation and refresh interval, so concurrent tabs queue one job.
    /// </summary>
    public string? RefreshKey { get; init; }

    public bool CanRefresh { get; init; } = true;

    /// <summary>Whether the Calendar pane can import into or clear this account's calendars. Only Outlook supports changes.</summary>
    public bool SupportsChanges { get; init; }

    public CalendarSnapshot? Included => Snapshot is null ? null : Snapshot with
    {
        Calendars = Snapshot.Calendars.Where(c => !Excluded.Contains(c.Id)).ToArray()
    };
}
