using System.Globalization;
using System.Net;
using System.Text.Json;
using Google.Apis.Calendar.v3.Data;
using Google.Apis.Requests;

namespace TayOs.Services;

internal interface IGoogleCalendarProvider : ICalendarReader;

/// <summary>
/// Reads Google Calendar with the official Calendar v3 client and the read-only <c>calendar.readonly</c> grant, to the same
/// contract as the Outlook reader: GET requests only, every calendar in the user's calendar list, expanded instances within the window, in UTC.
/// </summary>
internal sealed class GoogleCalendarProvider(HttpClient client,
    [FromKeyedServices(SyncCalendarJobHandler.GrantRefreshClientName)] HttpClient refreshClient, ConnectedAccountSettings settings,
    IDelegatedTokenRefresher tokenRefresher, TimeProvider clock)
    : IGoogleCalendarProvider
{
    internal const string ReadScope = "https://www.googleapis.com/auth/calendar.readonly";
    private const int MaxPages = 50;

    public Task<DelegatedTokens> RefreshGrantAsync(EmailMailbox mailbox, DelegatedTokens grant, CancellationToken ct)
    {
        var registration = settings.Find(ConnectedAccountSettings.Google);
        if (registration is null || string.IsNullOrEmpty(grant.RefreshToken))
        {
            throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
        }

        return tokenRefresher.RefreshAsync(refreshClient, registration, grant, clock.GetUtcNow(), ct);
    }

    public async Task<OutlookCalendar[]> ReadCalendarsAsync(EmailMailbox mailbox, DelegatedTokens grant,
        DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
    {
        if (settings.Find(ConnectedAccountSettings.Google) is not { } registration || registration.ClientId != grant.ClientId)
        {
            throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
        }

        // List every calendar before reading events, as the Outlook reader does.
        var listed = new List<(string Id, string Name)>();
        string? self = null;
        await foreach (var calendar in ReadPagesAsync(pageToken =>
        {
            var list = GoogleSdkSession.Calendar.CalendarList.List();
            list.MaxResults = 250;
            list.Fields = "items(id,summary,summaryOverride,primary),nextPageToken";
            list.PageToken = pageToken;
            return list;
        }, page => (page.Items, page.NextPageToken), grant, ct))
        {
            var id = Required(calendar.Id, "id");
            listed.Add((id, calendar.SummaryOverride is { Length: > 0 } custom ? custom : Required(calendar.Summary, "summary")));
            // The primary calendar's ID is the signed-in user's email: the attendee whose response is the user's own.
            if (calendar.Primary == true)
            {
                self = id;
            }
        }

        var calendars = new List<OutlookCalendar>();
        foreach (var (id, name) in listed)
        {
            var events = new List<CalendarEvent>();
            await foreach (var item in ReadPagesAsync(pageToken =>
            {
                var list = GoogleSdkSession.Calendar.Events.List(id);
                list.TimeMinDateTimeOffset = from.ToUniversalTime();
                list.TimeMaxDateTimeOffset = until.ToUniversalTime();
                list.SingleEvents = true;
                list.ShowDeleted = false;
                list.MaxResults = 250;
                list.TimeZone = "UTC";
                list.Fields = "items(id,iCalUID,summary,status,transparency,start,end,attendees(email,responseStatus)),nextPageToken";
                list.PageToken = pageToken;
                return list;
            }, page => (page.Items, page.NextPageToken), grant, ct))
            {
                events.Add(ParseEvent(item, self));
            }
            calendars.Add(new(id, name, events.ToArray()));
        }
        return calendars.ToArray();
    }

    private async IAsyncEnumerable<TItem> ReadPagesAsync<TPage, TItem>(Func<string?, IClientServiceRequest<TPage>> request,
        Func<TPage, (IList<TItem>? Items, string? NextPageToken)> read, DelegatedTokens grant,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct) where TPage : class
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        string? pageToken = null;
        for (var page = 0; ; page++)
        {
            if (page >= MaxPages)
            {
                throw new JsonException("Google Calendar returned too many pages.");
            }
            var (items, next) = read(await GetAsync(request(pageToken), grant, ct));
            foreach (var item in items ?? [])
            {
                yield return item ?? throw new JsonException("Google Calendar returned an invalid item.");
            }
            pageToken = next;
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

    // The SDK reads "items": null as no items. A present items field must be a list, so a malformed page can't replace
    // the last good agenda with an empty one.
    private static void ValidateItems(JsonElement root)
    {
        if (root.TryGetProperty("items", out var items) && items.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("Google Calendar returned an invalid items field.");
        }
    }

    // GooglePayloadException is a JsonException, so an unreadable page fails the sync like any other bad payload.
    private async Task<T> GetAsync<T>(IClientServiceRequest<T> request, DelegatedTokens grant, CancellationToken ct) where T : class
    {
        var (status, body, error) = await GoogleSdkSession.GetAsync(client, request, grant.AccessToken, ct, ValidateItems);
        if (body is not null)
        {
            return body;
        }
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
    internal static CalendarEvent ParseEvent(Event item, string? self)
    {
        var start = item.Start ?? throw new JsonException("Google Calendar omitted the start field.");
        var end = item.End ?? throw new JsonException("Google Calendar omitted the end field.");
        var allDayStart = Date(start);
        var allDayEnd = Date(end);
        if ((allDayStart is null) != (allDayEnd is null))
        {
            throw new JsonException("Google Calendar returned an event that mixes all-day and timed bounds.");
        }

        // All-day bounds are dates, with an exclusive end like Outlook's; use their UTC midnights as instants.
        var startInstant = allDayStart is { } startDate ? Midnight(startDate) : Instant(start);
        var endInstant = allDayEnd is { } endDate ? Midnight(endDate) : Instant(end);
        return new(Required(item.Id, "id"), item.ICalUID,
            item.Summary is { Length: > 0 } summary ? summary : "(No title)",
            startInstant, endInstant, allDayStart, allDayEnd,
            string.Equals(item.Transparency, "transparent", StringComparison.Ordinal) ? "free" : "busy",
            OwnResponse(item, self),
            string.Equals(item.Status, "cancelled", StringComparison.Ordinal));
    }

    // The signed-in user's own response, in Outlook's vocabulary, so BlocksTime treats both providers alike. Google's
    // attendees[].self marks the calendar this copy appears on, which on a shared calendar is someone else, so match
    // the user's email instead.
    private static string OwnResponse(Event item, string? self)
    {
        if (self is null)
        {
            return "none";
        }
        foreach (var attendee in item.Attendees?.OfType<EventAttendee>() ?? [])
        {
            if (string.Equals(attendee.Email, self, StringComparison.OrdinalIgnoreCase))
            {
                return attendee.ResponseStatus switch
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

    private static DateOnly? Date(EventDateTime bound) =>
        bound.Date is not { } text ? null
        : DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : throw new JsonException("Google Calendar returned an invalid event date.");

    private static DateTimeOffset Midnight(DateOnly date) => new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private static DateTimeOffset Instant(EventDateTime bound) =>
        DateTimeOffset.TryParse(Required(bound.DateTimeRaw, "dateTime"), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var instant)
            ? instant.ToUniversalTime() : throw new JsonException("Google Calendar returned an invalid event time.");

    private static string Required(string? value, string field) =>
        value is { Length: > 0 } text ? text : throw new JsonException($"Google Calendar omitted a required {field} field.");
}
