using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace TayOs.Services;

/// <summary>Reads one connection's calendars for <c>SyncCalendar</c>. Each provider implements it with read-only requests.</summary>
internal interface ICalendarReader
{
    Task<DelegatedTokens> RefreshGrantAsync(EmailMailbox mailbox, DelegatedTokens grant, CancellationToken ct);
    Task<OutlookCalendar[]> ReadCalendarsAsync(EmailMailbox mailbox, DelegatedTokens grant,
        DateTimeOffset from, DateTimeOffset until, CancellationToken ct);
}

internal interface IOutlookCalendarProvider : ICalendarReader;

// Stage and path are parser-owned metadata, never taken from the response.
internal sealed class OutlookCalendarPayloadException(string stage, string jsonPath)
    : Exception("Outlook returned unreadable calendar or authorization data.")
{
    public string Stage { get; } = stage;
    public string JsonPath { get; } = jsonPath;
}

internal sealed class GraphCalendarProvider(HttpClient client, ConnectedAccountSettings settings,
    IDelegatedTokenRefresher tokenRefresher, TimeProvider clock)
    : IOutlookCalendarProvider
{
    private const string GraphRoot = "https://graph.microsoft.com/v1.0/";
    private const string CalendarList = "calendar list";
    private const string Events = "events";
    private const string ItemPath = "$.value[*]";

    public async Task<DelegatedTokens> RefreshGrantAsync(EmailMailbox mailbox, DelegatedTokens grant, CancellationToken ct)
    {
        var registration = settings.Find(ConnectedAccountSettings.Graph);
        if (registration is null || string.IsNullOrEmpty(grant.RefreshToken))
        {
            throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
        }

        try
        {
            return await tokenRefresher.RefreshAsync(client, registration, grant, clock.GetUtcNow(), ct);
        }
        catch (JsonException)
        {
            throw new OutlookCalendarPayloadException("token", "$");
        }
    }

    public async Task<OutlookCalendar[]> ReadCalendarsAsync(EmailMailbox mailbox, DelegatedTokens grant,
        DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
    {
        if (settings.Find(ConnectedAccountSettings.Graph) is not { } registration || registration.ClientId != grant.ClientId)
        {
            throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
        }
        var range = $"startDateTime={Uri.EscapeDataString(from.ToString("O", CultureInfo.InvariantCulture))}"
            + $"&endDateTime={Uri.EscapeDataString(until.ToString("O", CultureInfo.InvariantCulture))}";
        var calendars = new List<OutlookCalendar>();
        await foreach (var calendar in ReadPagesAsync(GraphRoot + "me/calendars?$select=id,name", CalendarList, grant, ct))
        {
            var id = RequiredString(calendar, "id", CalendarList, ItemPath);
            var name = RequiredString(calendar, "name", CalendarList, ItemPath);
            var events = new List<CalendarEvent>();
            var endpoint = GraphRoot + $"me/calendars/{Uri.EscapeDataString(id)}/calendarView?{range}"
                + "&$select=id,iCalUId,subject,start,end,originalStartTimeZone,isAllDay,isCancelled,showAs,responseStatus";
            await foreach (var item in ReadPagesAsync(endpoint, Events, grant, ct))
            {
                events.Add(ParseEvent(item));
            }
            calendars.Add(new(id, name, events.ToArray()));
        }
        return calendars.ToArray();
    }

    private async IAsyncEnumerable<JsonElement> ReadPagesAsync(string first, string stage, DelegatedTokens grant,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var expectedPath = new Uri(first).AbsolutePath;
        for (string? next = first; next is not null;)
        {
            if (!Uri.TryCreate(next, UriKind.Absolute, out var uri) || uri.Scheme != "https"
                || uri.IdnHost != "graph.microsoft.com" || !uri.IsDefaultPort || uri.UserInfo.Length != 0
                || uri.AbsolutePath != expectedPath || !visited.Add(uri.AbsoluteUri))
            {
                throw new OutlookCalendarPayloadException(stage, "$['@odata.nextLink']");
            }
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", grant.AccessToken);
            request.Headers.Add("Prefer", "outlook.timezone=\"UTC\"");
            using var document = await SendAsync(request, stage, ct);
            var root = document.RootElement;
            foreach (var item in RequiredProperty(root, "value", JsonValueKind.Array, stage, "$").EnumerateArray())
            {
                yield return item;
            }
            next = root.TryGetProperty("@odata.nextLink", out var link) ? link.ValueKind switch
            {
                JsonValueKind.String => link.GetString(),
                JsonValueKind.Null => null,
                _ => throw new OutlookCalendarPayloadException(stage, "$['@odata.nextLink']")
            } : null;
        }
    }

    private async Task<JsonDocument> SendAsync(HttpRequestMessage request, string stage, CancellationToken ct)
    {
        using var response = await client.SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
        }
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new EmailProviderException(EmailProviderFailure.Throttled);
        }
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        try
        {
            return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        }
        catch (JsonException)
        {
            throw new OutlookCalendarPayloadException(stage, "$");
        }
    }

    internal static CalendarEvent ParseEvent(JsonElement item)
    {
        var start = GetInstant(item, "start");
        var end = GetInstant(item, "end");
        var allDay = RequiredBoolean(item, "isAllDay");
        var zone = allDay && OAuthEmailProvider.ReadString(item, "originalStartTimeZone") is { } zoneId
            ? CalendarAgenda.FindZone(zoneId) : null;
        var hasAllDayDates = allDay && (zone is not null
            || start.TimeOfDay == TimeSpan.Zero && end.TimeOfDay == TimeSpan.Zero);
        var response = item.TryGetProperty("responseStatus", out var status) ? OAuthEmailProvider.ReadString(status, "response") : null;
        // For a shifted all-day event with no usable original zone, keep the instants instead of inventing dates.
        return new(RequiredString(item, "id", Events, ItemPath), OAuthEmailProvider.ReadString(item, "iCalUId"),
            OAuthEmailProvider.ReadString(item, "subject") ?? "(No title)", start, end,
            hasAllDayDates ? EventDate(start, zone) : null,
            hasAllDayDates ? EventDate(end, zone) : null,
            OAuthEmailProvider.ReadString(item, "showAs") ?? "unknown", response ?? "none",
            RequiredBoolean(item, "isCancelled"))
        {
            HasUnknownAllDayDates = allDay && !hasAllDayDates
        };
    }

    // Graph may return the date itself at UTC midnight instead of an instant shifted from local midnight.
    private static DateOnly EventDate(DateTimeOffset instant, TimeZoneInfo? zone) =>
        DateOnly.FromDateTime(instant.TimeOfDay == TimeSpan.Zero || zone is null
            ? instant.UtcDateTime : TimeZoneInfo.ConvertTime(instant, zone).DateTime);

    private static DateTimeOffset GetInstant(JsonElement item, string field)
    {
        var value = RequiredProperty(item, field, JsonValueKind.Object, Events, ItemPath);
        var path = $"{ItemPath}.{field}";
        if (!string.Equals(RequiredString(value, "timeZone", Events, path), "UTC", StringComparison.OrdinalIgnoreCase))
        {
            throw new OutlookCalendarPayloadException(Events, $"{path}.timeZone");
        }
        return DateTimeOffset.TryParse(RequiredString(value, "dateTime", Events, path), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var instant)
            ? instant : throw new OutlookCalendarPayloadException(Events, $"{path}.dateTime");
    }

    private static string RequiredString(JsonElement item, string field, string stage, string path) =>
        OAuthEmailProvider.ReadString(item, field) is { Length: > 0 } text
            ? text : throw new OutlookCalendarPayloadException(stage, $"{path}.{field}");

    private static JsonElement RequiredProperty(JsonElement item, string field, JsonValueKind kind, string stage, string path) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(field, out var value) && value.ValueKind == kind
            ? value : throw new OutlookCalendarPayloadException(stage, $"{path}.{field}");

    private static bool RequiredBoolean(JsonElement item, string field) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(field, out var value)
            && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : throw new OutlookCalendarPayloadException(Events, $"{ItemPath}.{field}");
}
