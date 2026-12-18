namespace TayOs.Services;

/// <summary>
/// Holds each Outlook connection's calendar window in the shared, owner- and connection-scoped cache. There is
/// no PostgreSQL copy of calendar events (#99): a successful refresh writes the window, and Today reads it. The
/// cached window spans every calendar in UTC, so calendar inclusion and the device time zone are applied when
/// Today reads it and take effect immediately.
/// </summary>
internal sealed class CalendarAgendaCache(ISharedCache cache)
{
    /// <summary>How often Today queues a background refresh while it shows an agenda.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(15);

    /// <summary>A few refresh intervals, so one failed refresh keeps the last good agenda.</summary>
    public static readonly TimeSpan TimeToLive = RefreshInterval * 4;

    private const string Identifier = "outlook-calendar-window";

    public ValueTask SaveAsync(CacheScope scope, CalendarSnapshot snapshot, CancellationToken ct) =>
        cache.SetAsync(CacheFeature.Agenda, scope, Identifier, snapshot, TimeToLive, ct);

    public ValueTask<CalendarSnapshot?> ReadAsync(CacheScope scope, CancellationToken ct) =>
        cache.TryGetAsync<CalendarSnapshot>(CacheFeature.Agenda, scope, Identifier, ct);
}
