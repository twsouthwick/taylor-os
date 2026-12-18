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

internal sealed class GraphCalendarProvider(HttpClient client, ConnectedAccountSettings settings,
    IDelegatedTokenRefresher tokenRefresher, TimeProvider clock)
    : IOutlookCalendarProvider
{
    private const string GraphRoot = "https://graph.microsoft.com/v1.0/";

    public Task<DelegatedTokens> RefreshGrantAsync(EmailMailbox mailbox, DelegatedTokens grant, CancellationToken ct)
    {
        var registration = settings.Find(ConnectedAccountSettings.Graph);
        if (registration is null || string.IsNullOrEmpty(grant.RefreshToken))
        {
            throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
        }

        return tokenRefresher.RefreshAsync(client, registration, grant, clock.GetUtcNow(), ct);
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
        await foreach (var calendar in ReadPagesAsync(GraphRoot + "me/calendars?$select=id,name", grant, ct))
        {
            var id = Required(calendar, "id");
            var name = Required(calendar, "name");
            var events = new List<CalendarEvent>();
            var endpoint = GraphRoot + $"me/calendars/{Uri.EscapeDataString(id)}/calendarView?{range}"
                + "&$select=id,iCalUId,subject,start,end,originalStartTimeZone,isAllDay,isCancelled,showAs,responseStatus";
            await foreach (var item in ReadPagesAsync(endpoint, grant, ct))
            {
                events.Add(ParseEvent(item));
            }
            calendars.Add(new(id, name, events.ToArray()));
        }
        return calendars.ToArray();
    }

    private async IAsyncEnumerable<JsonElement> ReadPagesAsync(string first, DelegatedTokens grant,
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
                throw new JsonException("Graph returned an invalid calendar continuation.");
            }
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", grant.AccessToken);
            request.Headers.Add("Prefer", "outlook.timezone=\"UTC\"");
            using var document = await SendAsync(request, ct);
            var root = document.RootElement;
            foreach (var item in RequiredProperty(root, "value", JsonValueKind.Array).EnumerateArray())
            {
                yield return item;
            }
            next = OAuthEmailProvider.ReadString(root, "@odata.nextLink");
        }
    }

    private async Task<JsonDocument> SendAsync(HttpRequestMessage request, CancellationToken ct)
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
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    internal static CalendarEvent ParseEvent(JsonElement item)
    {
        var start = GetInstant(RequiredProperty(item, "start", JsonValueKind.Object));
        var end = GetInstant(RequiredProperty(item, "end", JsonValueKind.Object));
        var allDay = RequiredBoolean(item, "isAllDay");
        var originalZone = OAuthEmailProvider.ReadString(item, "originalStartTimeZone");
        var response = item.TryGetProperty("responseStatus", out var status) ? OAuthEmailProvider.ReadString(status, "response") : null;
        return new(Required(item, "id"), OAuthEmailProvider.ReadString(item, "iCalUId"),
            OAuthEmailProvider.ReadString(item, "subject") ?? "(No title)", start, end,
            allDay ? EventDate(start, originalZone) : null,
            allDay ? EventDate(end, originalZone) : null,
            OAuthEmailProvider.ReadString(item, "showAs") ?? "unknown", response ?? "none",
            RequiredBoolean(item, "isCancelled"));
    }

    private static DateOnly EventDate(DateTimeOffset instant, string? zoneId)
    {
        // Graph may return the date itself at UTC midnight instead of an instant shifted from local midnight.
        if (instant.UtcDateTime.TimeOfDay == TimeSpan.Zero)
        {
            return DateOnly.FromDateTime(instant.UtcDateTime);
        }
        var zone = zoneId is null ? null : CalendarAgenda.FindZone(zoneId);
        return zone is not null
            ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime)
            : throw new JsonException("Graph returned an all-day event without a supported original time zone.");
    }

    private static DateTimeOffset GetInstant(JsonElement value) =>
        string.Equals(Required(value, "timeZone"), "UTC", StringComparison.OrdinalIgnoreCase)
        && DateTimeOffset.TryParse(Required(value, "dateTime"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var instant)
            ? instant : throw new JsonException("Graph did not return a UTC calendar timestamp.");

    private static string Required(JsonElement item, string field) =>
        OAuthEmailProvider.ReadString(item, field) is { Length: > 0 } text
            ? text : throw new JsonException($"Graph omitted a required {field} field.");

    private static JsonElement RequiredProperty(JsonElement item, string field, JsonValueKind kind) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(field, out var value) && value.ValueKind == kind
            ? value : throw new JsonException($"Graph omitted or returned an invalid {field} field.");

    private static bool RequiredBoolean(JsonElement item, string field) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(field, out var value)
            && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : throw new JsonException($"Graph omitted or returned an invalid {field} field.");
}
