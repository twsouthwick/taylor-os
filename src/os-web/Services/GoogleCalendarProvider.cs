using System.Globalization;
using System.Net;
using System.Text.Json;

namespace TayOs.Services;

internal interface IGoogleCalendarProvider : ICalendarReader;

/// <summary>
/// Reads Google Calendar with the read-only <c>calendar.readonly</c> grant, to the same contract as the Outlook reader:
/// GET requests only, every calendar in the user's calendar list, expanded instances within the window, in UTC.
/// </summary>
internal sealed class GoogleCalendarProvider(HttpClient client, ConnectedAccountSettings settings,
    IDelegatedTokenRefresher tokenRefresher, TimeProvider clock)
    : IGoogleCalendarProvider
{
    internal const string Api = "https://www.googleapis.com/calendar/v3/";
    internal const string ReadScope = "https://www.googleapis.com/auth/calendar.readonly";
    private const int MaxPages = 50;

    public Task<DelegatedTokens> RefreshGrantAsync(EmailMailbox mailbox, DelegatedTokens grant, CancellationToken ct)
    {
        var registration = settings.Find(ConnectedAccountSettings.Google);
        if (registration is null || string.IsNullOrEmpty(grant.RefreshToken))
        {
            throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
        }

        return tokenRefresher.RefreshAsync(client, registration, grant, clock.GetUtcNow(), ct);
    }

    public async Task<OutlookCalendar[]> ReadCalendarsAsync(EmailMailbox mailbox, DelegatedTokens grant,
        DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
    {
        if (settings.Find(ConnectedAccountSettings.Google) is not { } registration || registration.ClientId != grant.ClientId)
        {
            throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
        }

        var range = $"timeMin={Uri.EscapeDataString(from.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture))}"
            + $"&timeMax={Uri.EscapeDataString(until.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture))}";
        // List every calendar before reading events, as the Outlook reader does.
        var listed = new List<(string Id, string Name)>();
        string? self = null;
        await foreach (var calendar in ReadPagesAsync("users/me/calendarList?maxResults=250"
            + "&fields=items(id,summary,summaryOverride,primary),nextPageToken", grant, ct))
        {
            var id = Required(calendar, "id");
            listed.Add((id,
                OAuthEmailProvider.ReadString(calendar, "summaryOverride") is { Length: > 0 } custom ? custom : Required(calendar, "summary")));
            // The primary calendar's ID is the signed-in user's email: the attendee whose response is the user's own.
            if (calendar.TryGetProperty("primary", out var primary) && primary.ValueKind == JsonValueKind.True)
            {
                self = id;
            }
        }

        var calendars = new List<OutlookCalendar>();
        foreach (var (id, name) in listed)
        {
            var events = new List<CalendarEvent>();
            var path = $"calendars/{Uri.EscapeDataString(id)}/events?{range}&singleEvents=true&showDeleted=false"
                + "&maxResults=250&timeZone=UTC"
                + "&fields=items(id,iCalUID,summary,status,transparency,start,end,attendees(email,responseStatus)),nextPageToken";
            await foreach (var item in ReadPagesAsync(path, grant, ct))
            {
                events.Add(ParseEvent(item, self));
            }
            calendars.Add(new(id, name, events.ToArray()));
        }
        return calendars.ToArray();
    }

    private async IAsyncEnumerable<JsonElement> ReadPagesAsync(string first, DelegatedTokens grant,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        string? pageToken = null;
        for (var page = 0; ; page++)
        {
            if (page >= MaxPages)
            {
                throw new JsonException("Google Calendar returned too many pages.");
            }
            var url = Api + first + (pageToken is null ? "" : $"&pageToken={Uri.EscapeDataString(pageToken)}");
            using var document = await GetAsync(url, grant, ct);
            var root = document.RootElement;
            if (root.TryGetProperty("items", out var items))
            {
                if (items.ValueKind != JsonValueKind.Array)
                {
                    throw new JsonException("Google Calendar returned an invalid items field.");
                }
                foreach (var item in items.EnumerateArray())
                {
                    yield return item;
                }
            }
            pageToken = OAuthEmailProvider.ReadString(root, "nextPageToken");
            if (pageToken is null)
            {
                yield break;
            }
            if (!tokens.Add(pageToken))
            {
                throw new JsonException("Google Calendar repeated a page token.");
            }
        }
    }

    private async Task<JsonDocument> GetAsync(string url, DelegatedTokens grant, CancellationToken ct)
    {
        var (status, body) = await InboxReaderHttp.GetAsync(client, url, grant.AccessToken, ct);
        if (status is >= HttpStatusCode.OK and <= (HttpStatusCode)299 && body is not null)
        {
            return body;
        }

        var error = InboxReaderHttp.ErrorText(body);
        body?.Dispose();
        if (status == HttpStatusCode.Forbidden && error.Contains("rateLimitExceeded", StringComparison.OrdinalIgnoreCase))
        {
            throw new EmailProviderException(EmailProviderFailure.Throttled);
        }
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
        }
        throw new EmailProviderException(EmailProviderFailure.Transient);
    }

    /// <param name="self">The signed-in user's email, from the primary calendar. Null when the account has no primary calendar.</param>
    internal static CalendarEvent ParseEvent(JsonElement item, string? self)
    {
        var start = RequiredProperty(item, "start");
        var end = RequiredProperty(item, "end");
        var allDayStart = Date(start);
        var allDayEnd = Date(end);
        if ((allDayStart is null) != (allDayEnd is null))
        {
            throw new JsonException("Google Calendar returned an event that mixes all-day and timed bounds.");
        }

        // All-day bounds are dates, with an exclusive end like Outlook's; use their UTC midnights as instants.
        var startInstant = allDayStart is { } startDate ? Midnight(startDate) : Instant(start);
        var endInstant = allDayEnd is { } endDate ? Midnight(endDate) : Instant(end);
        var transparency = OAuthEmailProvider.ReadString(item, "transparency");
        return new(Required(item, "id"), OAuthEmailProvider.ReadString(item, "iCalUID"),
            OAuthEmailProvider.ReadString(item, "summary") is { Length: > 0 } summary ? summary : "(No title)",
            startInstant, endInstant, allDayStart, allDayEnd,
            string.Equals(transparency, "transparent", StringComparison.Ordinal) ? "free" : "busy",
            OwnResponse(item, self),
            string.Equals(OAuthEmailProvider.ReadString(item, "status"), "cancelled", StringComparison.Ordinal));
    }

    // The signed-in user's own response, in Outlook's vocabulary, so BlocksTime treats both providers alike. Google's
    // attendees[].self marks the calendar this copy appears on, which on a shared calendar is someone else, so match
    // the user's email instead.
    private static string OwnResponse(JsonElement item, string? self)
    {
        if (self is null || !item.TryGetProperty("attendees", out var attendees) || attendees.ValueKind != JsonValueKind.Array)
        {
            return "none";
        }
        foreach (var attendee in attendees.EnumerateArray())
        {
            if (attendee.ValueKind == JsonValueKind.Object
                && string.Equals(OAuthEmailProvider.ReadString(attendee, "email"), self, StringComparison.OrdinalIgnoreCase))
            {
                return OAuthEmailProvider.ReadString(attendee, "responseStatus") switch
                {
                    "accepted" => "accepted",
                    "declined" => "declined",
                    "tentative" => "tentativelyAccepted",
                    "needsAction" => "notResponded",
                    _ => "none"
                };
            }
        }
        return "none";
    }

    private static DateOnly? Date(JsonElement bound) =>
        OAuthEmailProvider.ReadString(bound, "date") is not { } text ? null
        : DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : throw new JsonException("Google Calendar returned an invalid event date.");

    private static DateTimeOffset Midnight(DateOnly date) => new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private static DateTimeOffset Instant(JsonElement bound) =>
        DateTimeOffset.TryParse(Required(bound, "dateTime"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var instant)
            ? instant.ToUniversalTime() : throw new JsonException("Google Calendar returned an invalid event time.");

    private static string Required(JsonElement item, string field) =>
        OAuthEmailProvider.ReadString(item, field) is { Length: > 0 } text
            ? text : throw new JsonException($"Google Calendar omitted a required {field} field.");

    private static JsonElement RequiredProperty(JsonElement item, string field) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Object
            ? value : throw new JsonException($"Google Calendar omitted or returned an invalid {field} field.");
}
