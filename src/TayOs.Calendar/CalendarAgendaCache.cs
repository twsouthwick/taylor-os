using System.Globalization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Calendar;

/// <summary>
/// Holds each connection's calendar window in the shared, owner- and connection-scoped cache. There is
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

    /// <summary>
    /// The request ID for a background refresh in the current refresh interval. The job queue deduplicates request
    /// IDs per owner, so tabs that see the same miss queue one refresh, and a new interval or generation (after a
    /// reconnect) allows another.
    /// </summary>
    public static string RefreshKey(string connectionId, long generation, DateTimeOffset now) =>
        string.Create(CultureInfo.InvariantCulture,
            $"calendar-refresh:{connectionId}:g{generation}:{now.ToUnixTimeSeconds() / (long)RefreshInterval.TotalSeconds}");
}

internal static class CalendarAgendaCacheRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddCalendarAgendaCache()
        {
            builder.Builder.Services.TryAddSingleton<CalendarAgendaCache>();
            return builder;
        }
    }
}
