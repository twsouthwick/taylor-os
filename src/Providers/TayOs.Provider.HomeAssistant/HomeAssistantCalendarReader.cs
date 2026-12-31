using System.Globalization;
using System.Text.Json;
using TayOs.Calendar;
using TayOs.Services;
using static TayOs.Provider.HomeAssistant.HomeAssistantApi;

namespace TayOs.Provider.HomeAssistant;

/// <summary>
/// Reads every calendar entity the token's user can see, with the server expanding recurring events for the window.
/// Any failed, malformed or oversized response fails the whole read rather than returning part of it.
/// </summary>
internal sealed class HomeAssistantCalendarReader(HttpClient client) : ICalendarReadFeature
{
    internal const int MaxCalendars = 50;
    internal const int MaxEvents = 5_000;
    private const int MaxNameLength = 200;
    private const int MaxSummaryLength = 500;
    private const int MaxLocationLength = 500;

    public async Task<ProviderCalendar[]> ReadCalendarsAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
    {
        if (!(await ReadComponentsAsync(client, ct)).Contains("calendar"))
            return [];

        var calendars = new List<ProviderCalendar>();
        var events = 0;
        foreach (var (entity, name) in await ListCalendarsAsync(ct))
        {
            var read = await ReadEventsAsync(entity, from, until, ct);
            events += read.Length;
            if (events > MaxEvents)
                throw Incomplete();
            calendars.Add(new(Hash(entity), name, read));
        }
        return [.. calendars];
    }

    private async Task<List<(string Entity, string Name)>> ListCalendarsAsync(CancellationToken ct)
    {
        using var json = await GetJsonAsync(client, "api/calendars", ct);
        if (json.RootElement.ValueKind != JsonValueKind.Array)
            throw Incomplete();

        var seen = 0;
        var calendars = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in json.RootElement.EnumerateArray())
        {
            // Entries the server shouldn't send are dropped but still count toward the limit.
            if (++seen > MaxCalendars)
                throw Incomplete();
            var entity = Raw(item, "entity_id");
            if (!IsEntity(entity, "calendar") || calendars.ContainsKey(entity!))
                continue;
            calendars[entity!] = Text(item, "name", MaxNameLength) ?? ObjectName(entity!);
        }
        return [.. calendars.Select(pair => (pair.Key, pair.Value))];
    }

    private async Task<CalendarEvent[]> ReadEventsAsync(string entity, DateTimeOffset from, DateTimeOffset until,
        CancellationToken ct)
    {
        var path = $"api/calendars/{entity}?start={Uri.EscapeDataString(Wire(from))}&end={Uri.EscapeDataString(Wire(until))}";
        using var json = await GetJsonAsync(client, path, ct);
        if (json.RootElement.ValueKind != JsonValueKind.Array || json.RootElement.GetArrayLength() > MaxEvents)
            throw Incomplete();

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var events = new List<CalendarEvent>();
        foreach (var item in json.RootElement.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            var mapped = Map(entity, item);
            // Events without a UID have no stable identity; number repeats so each keeps a distinct ID.
            var id = mapped.Id;
            for (var repeat = 1; !ids.Add(id); repeat++)
                id = Hash($"{mapped.Id}\n{repeat}");
            events.Add(mapped with { Id = id });
        }
        return [.. events.OrderBy(item => item.Start).ThenBy(item => item.End)];
    }

    private static CalendarEvent Map(string entity, JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
            throw Incomplete();
        var (start, allDayStart) = Bound(item, "start");
        var (end, allDayEnd) = Bound(item, "end");
        if ((allDayStart is null) != (allDayEnd is null) || end < start)
            throw Incomplete();

        var summary = Text(item, "summary", MaxSummaryLength);
        var uid = Raw(item, "uid");
        var recurrence = Raw(item, "recurrence_id");
        var identity = !string.IsNullOrEmpty(uid)
            ? $"{entity}\nuid\n{uid}\n{recurrence}"
            : $"{entity}\nevent\n{start:O}\n{end:O}\n{summary}";
        return new(Hash(identity), null, summary ?? "(No title)", start, end, allDayStart, allDayEnd, "busy", "none",
            string.Equals(Raw(item, "status"), "cancelled", StringComparison.OrdinalIgnoreCase))
        {
            Location = Text(item, "location", MaxLocationLength)
        };
    }

    // All-day bounds are dates with an exclusive end; use their UTC midnights as instants, as other providers do.
    private static (DateTimeOffset Instant, DateOnly? Date) Bound(JsonElement item, string property)
    {
        if (!item.TryGetProperty(property, out var bound) || bound.ValueKind != JsonValueKind.Object)
            throw Incomplete();
        if (Raw(bound, "date") is { } text)
            return ParseDate(text) is { } date ? (new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), date) : throw Incomplete();
        return Raw(bound, "dateTime") is { } time && ParseInstant(time) is { } instant ? (instant, null) : throw Incomplete();
    }

    private static string Wire(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'+00:00'", CultureInfo.InvariantCulture);
}
