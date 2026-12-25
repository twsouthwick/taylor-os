using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Provider.ICalendar;
using TayOs.Services;
using static TayOs.Provider.CalDav.CalDavProtocol;

namespace TayOs.Provider.CalDav;

internal readonly record struct CalDavCacheKey(Guid Owner, string Account, Guid Revision);

internal sealed record CalDavObject(string? ETag, string Data);

/// <summary>A calendar's objects for a read window, with the markers that tell whether they're still current.</summary>
internal sealed record CalDavCollectionState(DateTimeOffset From, DateTimeOffset Until, string? CTag, string? SyncToken,
    IReadOnlyDictionary<string, CalDavObject> Objects)
{
    public bool Covers(DateTimeOffset from, DateTimeOffset until) => From <= from && Until >= until;
    public long DataLength => Objects.Sum(item => (long)item.Value.Data.Length);
    public long Size => DataLength + 1;
}

internal sealed record CalDavState(CalDavHome Home, IReadOnlyDictionary<string, CalDavCollectionState> Calendars);

internal sealed class CalDavCache : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 64 * 1024 * 1024 });

    public CalDavState? Get(CalDavCacheKey key) => _cache.Get<CalDavState>(key);
    public void Remove(CalDavCacheKey key) => _cache.Remove(key);
    public void Save(CalDavCacheKey key, CalDavState state) =>
        _cache.Set(key, state, new MemoryCacheEntryOptions
        {
            Size = state.Calendars.Values.Sum(calendar => calendar.Size) + 1,
            SlidingExpiration = TimeSpan.FromHours(1)
        });

    public void Dispose() => _cache.Dispose();
}

/// <summary>
/// Reads each event calendar with a calendar-query REPORT for the window, then keeps it current with sync-collection when the
/// server offers a sync token, or skips unchanged calendars by CTag, falling back to a full read when neither helps.
/// </summary>
internal sealed class CalDavReadFeature(HttpClient client, CalDavCache cache, CalDavCacheKey key) : ICalendarReadFeature
{
    private const int MaxObjects = 10_000;
    private const int MultigetBatch = 100;
    // Query a padded window: floating times and all-day dates fall a day either side of UTC.
    private static readonly TimeSpan Padding = TimeSpan.FromDays(2);

    public async Task<ProviderCalendar[]> ReadCalendarsAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
    {
        var cached = cache.Get(key);
        var home = cached?.Home ?? await CalDavDiscovery.DiscoverAsync(client, ct);
        var collections = await CalDavDiscovery.ListCalendarsAsync(client, home.Home, ct);
        if (collections is null && cached is not null)
        {
            // The home moved; discover it again once.
            cached = null;
            home = await CalDavDiscovery.DiscoverAsync(client, ct);
            collections = await CalDavDiscovery.ListCalendarsAsync(client, home.Home, ct);
        }
        if (collections is null)
            throw new AccountProviderException(AccountProviderFailure.NotFound);

        var states = new Dictionary<string, CalDavCollectionState>(StringComparer.Ordinal);
        var budget = new PayloadBudget();
        var calendars = new List<ProviderCalendar>();
        foreach (var collection in collections)
        {
            var id = Key(collection.Href);
            var previous = cached?.Calendars.GetValueOrDefault(id);
            var state = await ReadCollectionAsync(collection, previous, from, until, budget, ct);
            states[id] = state;
            calendars.Add(new(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))), collection.Name,
                Expand(state, from, until, ct)));
        }
        cache.Save(key, new(home, states));
        return [.. calendars];
    }

    private async Task<CalDavCollectionState> ReadCollectionAsync(CalDavCollection collection, CalDavCollectionState? previous,
        DateTimeOffset from, DateTimeOffset until, PayloadBudget budget, CancellationToken ct)
    {
        var mark = budget.Used;
        if (previous is not null && previous.Covers(from, until))
        {
            if (collection.SyncToken is { } token && token == previous.SyncToken
                || collection.SyncToken is null && collection.CTag is { } tag && tag == previous.CTag)
            {
                budget.Add(previous.DataLength);
                return previous;
            }
            if (previous.SyncToken is { } since && collection.SyncToken is not null)
            {
                budget.Add(previous.DataLength);
                if (await SyncAsync(collection, previous, since, budget, ct) is { } synced)
                    return synced;
                budget.Reset(mark);
            }
        }
        return await QueryAsync(collection, from, until, budget, ct);
    }

    private async Task<CalDavCollectionState> QueryAsync(CalDavCollection collection, DateTimeOffset from, DateTimeOffset until,
        PayloadBudget budget, CancellationToken ct)
    {
        var (status, body) = await SendAsync(client, "REPORT", collection.Href, 1,
            CalDavDiscovery.CalendarQuery(from - Padding, until + Padding), ct);
        if (body is null)
            throw new AccountProviderException(status is HttpStatusCode.NotFound or HttpStatusCode.Gone
                ? AccountProviderFailure.NotFound : AccountProviderFailure.Incomplete);
        var objects = new Dictionary<string, CalDavObject>(StringComparer.Ordinal);
        AddObjects(objects, collection, body, budget);
        return new(from, until, collection.CTag, collection.SyncToken, objects);
    }

    private async Task<CalDavCollectionState?> SyncAsync(CalDavCollection collection, CalDavCollectionState previous, string since,
        PayloadBudget budget, CancellationToken ct)
    {
        var (_, changes) = await SendAsync(client, "REPORT", collection.Href, 0, CalDavDiscovery.SyncCollection(since), ct);
        // An expired or unsupported token (RFC 6578 valid-sync-token) or a truncated result needs a full read.
        if (changes?.SyncToken is not { } token || changes.Responses.Any(response => response.Status == 507))
            return null;

        var objects = new Dictionary<string, CalDavObject>(previous.Objects, StringComparer.Ordinal);
        var fetch = new List<Uri>();
        foreach (var change in changes.Responses)
        {
            if (SameResource(change.Href, collection.Href))
                continue;
            var id = Key(change.Href);
            if (change.Status is 404 or 410)
                Remove(objects, id, budget);
            else if (Text(change[Dav + "getetag"], 1024) is not { } etag
                     || objects.GetValueOrDefault(id)?.ETag != etag)
                fetch.Add(change.Href);
        }
        foreach (var batch in fetch.Chunk(MultigetBatch))
        {
            var (_, body) = await SendAsync(client, "REPORT", collection.Href, 1, CalDavDiscovery.Multiget(batch), ct);
            // Every requested object must be answered, or the new token would hide one we never read.
            var answered = body?.Responses.Select(response => Key(response.Href)).ToHashSet(StringComparer.Ordinal);
            if (answered is null || batch.Any(href => !answered.Contains(Key(href))))
                return null;
            foreach (var missing in body!.Responses.Where(response => response.Status is 404 or 410))
                Remove(objects, Key(missing.Href), budget);
            AddObjects(objects, collection, body, budget);
        }
        return previous with { CTag = collection.CTag, SyncToken = token, Objects = objects };
    }

    private static void AddObjects(Dictionary<string, CalDavObject> objects, CalDavCollection collection, DavMultistatus body,
        PayloadBudget budget)
    {
        foreach (var response in body.Responses)
        {
            if (response.Status is 404 or 410 || SameResource(response.Href, collection.Href))
                continue;
            if (response[CalDavProtocol.Cal + "calendar-data"]?.Value is not { Length: > 0 } data)
                throw Unreadable("calendar-data");
            var id = Key(response.Href);
            Remove(objects, id, budget);
            budget.Add(data.Length);
            objects[id] = new(Text(response[Dav + "getetag"], 1024), data);
            if (objects.Count > MaxObjects)
                throw Unreadable("object limit");
        }
    }

    private static void Remove(Dictionary<string, CalDavObject> objects, string id, PayloadBudget budget)
    {
        if (objects.Remove(id, out var removed))
            budget.Add(-removed.Data.Length);
    }

    /// <summary>Bounds the calendar data one read holds across all of an account's calendars.</summary>
    private sealed class PayloadBudget
    {
        private const long MaxCharacters = 32L * 1024 * 1024;
        public long Used { get; private set; }

        public void Add(long characters)
        {
            Used += characters;
            if (Used > MaxCharacters)
                throw Unreadable("payload limit");
        }

        public void Reset(long used) => Used = used;
    }

    private static CalendarEvent[] Expand(CalDavCollectionState state, DateTimeOffset from, DateTimeOffset until,
        CancellationToken ct)
    {
        var budget = new ICalendarBudget();
        var events = new List<CalendarEvent>();
        foreach (var item in state.Objects.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            ICalendarText.Guard(() =>
            {
                new ICalendarOccurrences(ICalendarText.Load(item.Value.Data, ct), from, until, budget, ct).ReadInto(events);
                return 0;
            });
        }
        return ICalendarOccurrences.Sort(events);
    }
}
