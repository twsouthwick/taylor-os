using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TayOs.Services;

namespace TayOs.Calendar;

/// <summary>
/// Holds each connection's calendar window in the shared, owner- and connection-scoped cache. There is
/// no PostgreSQL copy of calendar events (#99): a successful refresh writes the window, and Today reads it. The
/// cached window spans every calendar in UTC, so calendar inclusion and the device time zone are applied when
/// Today reads it and take effect immediately.
/// </summary>
internal sealed class CalendarAgendaCache(Guid owner, ISharedCache cache)
{
    /// <summary>How often Today queues a background refresh while it shows an agenda.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(15);

    /// <summary>A few refresh intervals, so one failed refresh keeps the last good agenda.</summary>
    public static readonly TimeSpan TimeToLive = RefreshInterval * 4;

    private const string Identifier = "outlook-calendar-window";

    /// <summary>Saves the agenda for <see cref="TimeToLive"/>, or for the account's shorter maximum cache age.</summary>
    public ValueTask SaveAsync(string alias, long generation, CalendarSnapshot snapshot, TimeSpan? maxCacheAge, CancellationToken ct)
    {
        var (scope, identifier) = CacheAddress(alias, generation);
        var lifetime = maxCacheAge is { } age && age < TimeToLive ? age : TimeToLive;
        return cache.SetAsync(CacheFeature.Agenda, scope, identifier, snapshot, lifetime, ct);
    }

    public ValueTask<CalendarSnapshot?> ReadAsync(string alias, long generation, CancellationToken ct)
    {
        var (scope, identifier) = CacheAddress(alias, generation);
        return cache.TryGetAsync<CalendarSnapshot>(CacheFeature.Agenda, scope, identifier, ct);
    }

    private (CacheScope Scope, string Identifier) CacheAddress(string alias, long generation)
    {
        if (alias.Length is > 0 and <= 64 && alias.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return (CacheScope.Connection(owner, alias, generation), Identifier);

        // Local aliases can contain separators. Keep existing keys for ordinary aliases and give encoded ones a separate identifier.
        var partition = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(alias)));
        return (CacheScope.Connection(owner, partition, generation), $"{Identifier}:{alias}");
    }

    /// <summary>
    /// The request ID for a background refresh in the current refresh interval. The job queue deduplicates request
    /// IDs per owner, so tabs that see the same miss queue one refresh, and a new interval or generation (after a
    /// reconnect) allows another.
    /// </summary>
    public static string RefreshKey(string connectionId, long generation, DateTimeOffset now) =>
        string.Create(CultureInfo.InvariantCulture,
            $"calendar-refresh:{connectionId}:g{generation}:{now.ToUnixTimeSeconds() / (long)RefreshInterval.TotalSeconds}");
}
