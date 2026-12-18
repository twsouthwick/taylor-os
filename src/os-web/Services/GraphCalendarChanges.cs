using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TayOs.Models;

namespace TayOs.Services;

internal sealed partial class GraphCalendarChanges(HttpClient client) : IOutlookCalendarChanges
{
    private const string Root = "https://graph.microsoft.com/v1.0/me";
    private const int EventLimit = 500;
    private const int ScanLimit = 5000;
    private const string SourceProperty = "String {6d3f2a8e-5b7c-4e19-9a42-1c8b7e0f3d55} Name CalendarUtilitiesSource";
    private const string SourceIdProperty = "String {6d3f2a8e-5b7c-4e19-9a42-1c8b7e0f3d55} Name CalendarUtilitiesSourceEventId";
    private const string TagExpansion = $"singleValueExtendedProperties($filter=id eq '{SourceProperty}')";
    private const string Fields = "id,type,subject,start,end,isAllDay,isCancelled,originalStartTimeZone,"
        + "location,showAs,sensitivity,attendees,isOrganizer,changeKey,seriesMasterId,originalStart,occurrenceId,recurrence";
    private const string SafetyFields = "id,type,attendees,isOrganizer,changeKey,seriesMasterId,originalStart,occurrenceId,isCancelled,start,end";
    private const string MasterFields = Fields + ",exceptionOccurrences,cancelledOccurrences";

    public async Task<CalendarChangeSet> PreviewAsync(CalendarChangeRequest request, MailboxGrant destination,
        MailboxGrant? source, CancellationToken ct)
    {
        var (from, until) = Window(request);
        var target = await ReadCalendar(request.Destination, destination, writable: true, ct);
        if (request.Source is null && source is null)
        {
            return await PreviewClear(target, from, until, ct);
        }
        if (request.Source is null || source is null)
        {
            throw Stale();
        }
        ValidateGrant(request.Source, source);
        if (source.ProviderAccountId == destination.ProviderAccountId
            && request.Source.CalendarId == request.Destination.CalendarId)
        {
            throw new JobFailedException("same_calendar", "Choose a different destination calendar.");
        }
        var origin = await ReadCalendar(request.Source, source, writable: false, ct);
        return await PreviewImport(origin, target, from, until, request.RemoveMissing, ct);
    }

    public async Task<string?> ApplyAsync(CalendarSelection destination, MailboxGrant grant, CalendarChange change,
        IReadOnlyDictionary<string, string> created, Func<CancellationToken, Task<IAsyncDisposable>> beforeWrite,
        CancellationToken ct)
    {
        var calendar = await ReadCalendar(destination, grant, writable: true, ct);
        string? masterId = change.MasterId;
        if (change.MasterKey is { } key)
        {
            if (masterId is not null || !created.TryGetValue(key, out masterId) || string.IsNullOrEmpty(masterId))
            {
                throw Stale();
            }
        }

        var id = change.EventId;
        var isCreate = change.Body is not null && id is null && change.Slot is null;
        var endpoint = calendar.Path + "/events";
        string? etag = null;
        if (!isCreate)
        {
            JsonElement current;
            if (masterId is not null)
            {
                if (change.Series || change.Slot is null)
                {
                    throw Stale();
                }
                var master = change.ExpectedTag is null
                    ? await ReadEvent(calendar, masterId, SafetyFields, ct)
                    : (await ReadMaster(calendar, masterId, ct)).Master;
                VerifyTarget(master, masterId, "seriesMaster", change.ExpectedTag);
                if (True(master, "isCancelled"))
                {
                    throw Stale();
                }
                if (id is null)
                {
                    current = await FindOccurrence(calendar, masterId, change.Slot, change.Zone, ct);
                    id = Id(current);
                    // This action's target did not exist at preview: only a generated instance may be changed.
                    if (Text(current, "type") != "occurrence" || change.MasterKey is null)
                    {
                        throw Stale();
                    }
                }
                current = await ReadEvent(calendar, id, SafetyFields, ct,
                    IsDate(change.Slot) ? change.Zone ?? throw Unsupported() : "UTC");
                if (Text(current, "seriesMasterId") != masterId
                    || Text(current, "type") is not ("occurrence" or "exception")
                    || !MatchesSlot(current, change.Slot, change.Zone)
                    || (change.MasterKey is not null && Text(current, "type") != "occurrence"))
                {
                    throw Stale();
                }
                VerifyTarget(current, id, Text(current, "type")!, null);
            }
            else if (change.Series)
            {
                if (id is null || change.ExpectedTag is null || change.Slot is not null)
                {
                    throw Stale();
                }
                var master = await ReadMaster(calendar, id, ct);
                VerifyMaster(master, change.ExpectedTag);
                if (change.Body is not null && (master.Exceptions.Length != 0 || master.Cancelled.Length != 0))
                {
                    throw Stale();
                }
                current = master.Master;
            }
            else
            {
                if (id is null || change.Slot is not null || (change.Body is not null && change.ExpectedTag is null))
                {
                    throw Stale();
                }
                current = await ReadEvent(calendar, id, SafetyFields, ct, expand: TagExpansion);
                VerifyTarget(current, id, "singleInstance", change.ExpectedTag);
            }
            etag = ETag(current);
            if (change.ETag is not null ? etag != change.ETag : change.MasterKey is null)
            {
                throw Stale();
            }
            endpoint += "/" + Segment(id);
        }
        else if (masterId is not null || change.ExpectedTag is not null || change.ETag is not null)
        {
            throw Stale();
        }

        var method = isCreate ? HttpMethod.Post : change.Body is null ? HttpMethod.Delete : HttpMethod.Patch;
        using var message = CreateRequest(calendar.Grant, method, new Uri(endpoint), "UTC");
        if (etag is not null)
        {
            message.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
        }
        if (change.Body is { } body)
        {
            ValidateWriteBody(body, isCreate, change.Series, masterId is not null);
            message.Content = new StringContent(body.GetRawText(), Encoding.UTF8, "application/json");
        }

        await using var guard = await beforeWrite(ct);
        ct.ThrowIfCancellationRequested();
        using var response = await client.SendAsync(message, CancellationToken.None);
        EnsureSuccess(response, write: true);
        if (response.StatusCode == HttpStatusCode.NoContent && !isCreate)
        {
            return null;
        }
        if (method == HttpMethod.Delete)
        {
            throw new JsonException("Microsoft did not confirm the calendar event deletion.");
        }
        var result = await ReadJson(response, CancellationToken.None);
        if (Text(result, "id") is not { Length: > 0 } confirmedId)
        {
            throw new JsonException("Microsoft did not confirm the calendar event ID.");
        }
        return isCreate ? confirmedId : null;
    }

    private async Task<Calendar> ReadCalendar(CalendarSelection selection, MailboxGrant grant, bool writable,
        CancellationToken ct)
    {
        ValidateGrant(selection, grant);
        var path = Root + "/calendars/" + Segment(selection.CalendarId);
        var data = await Get(grant, path + "?$select=id,name,canEdit", "UTC", ct);
        if (Text(data, "id") != selection.CalendarId)
        {
            throw Stale();
        }
        if (writable && !True(data, "canEdit"))
        {
            throw new JobFailedException("calendar_read_only", "The destination Outlook calendar is not writable.");
        }
        return new(path, selection.CalendarId, Text(data, "name") ?? "Unnamed calendar", grant);
    }

    private static void ValidateGrant(CalendarSelection selection, MailboxGrant grant)
    {
        if (selection.Connection != grant.ConnectionId || grant.Provider != ConnectedAccountProviders.Graph
            || string.IsNullOrEmpty(grant.ProviderAccountId))
        {
            throw Stale();
        }
    }

    private static (DateTimeOffset Start, DateTimeOffset End) Window(CalendarChangeRequest request)
    {
        try
        {
            return request.GetWindow();
        }
        catch (CalendarChangeRejectedException)
        {
            throw new JobFailedException("calendar_range", $"Choose a UTC date range of 1 to {CalendarChangeRequest.MaxDays} days.");
        }
    }

    private static string Segment(string id) =>
        string.IsNullOrEmpty(id) || id is "." or ".." || id.Any(char.IsControl)
            ? throw Stale() : Uri.EscapeDataString(id);

    private static string Format(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);

    private static string Range(DateTimeOffset from, DateTimeOffset until) =>
        $"startDateTime={Uri.EscapeDataString(Format(from))}&endDateTime={Uri.EscapeDataString(Format(until))}";

    private static string Query(string select, string? expand = null) =>
        "$select=" + Uri.EscapeDataString(select) + (expand is null ? "" : "&$expand=" + Uri.EscapeDataString(expand));

    private static string View(Calendar calendar, DateTimeOffset from, DateTimeOffset until, string? expand = null) =>
        calendar.Path + "/calendarView?" + Range(from, until) + "&$top=100&" + Query(Fields, expand);

    private async Task<JsonElement> ReadEvent(Calendar calendar, string id, string fields, CancellationToken ct,
        string zone = "UTC", string? expand = null)
    {
        var data = await Get(calendar.Grant, calendar.Path + "/events/" + Segment(id) + "?" + Query(fields, expand), zone, ct);
        return Text(data, "id") == id ? data : throw Stale();
    }

    private async Task<JsonElement> Get(MailboxGrant grant, string path, string zone, CancellationToken ct)
    {
        using var request = CreateRequest(grant, HttpMethod.Get, new Uri(path), zone);
        using var response = await client.SendAsync(request, ct);
        EnsureSuccess(response, write: false);
        return await ReadJson(response, ct);
    }

    private async Task<JsonElement[]> Pages(Calendar calendar, string first, string zone, int limit, CancellationToken ct,
        string? expectedPath = null, string? alternatePath = null)
    {
        var path = expectedPath ?? new Uri(first).AbsolutePath;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<JsonElement>();
        for (string? next = first; next is not null;)
        {
            if (!Uri.TryCreate(next, UriKind.Absolute, out var uri) || uri.Scheme != "https"
                || uri.IdnHost != "graph.microsoft.com" || !uri.IsDefaultPort || uri.UserInfo.Length != 0
                || uri.Fragment.Length != 0 || (uri.AbsolutePath != path && uri.AbsolutePath != alternatePath)
                || visited.Count >= ScanLimit || !visited.Add(uri.AbsoluteUri))
            {
                throw new JobFailedException("calendar_paging", "Microsoft returned an invalid calendar continuation.");
            }
            var page = await Get(calendar.Grant, uri.AbsoluteUri, zone, ct);
            if (Value(page, "value").ValueKind != JsonValueKind.Array)
            {
                throw Unsupported();
            }
            foreach (var row in page.GetProperty("value").EnumerateArray())
            {
                if (rows.Count == limit)
                {
                    throw Limit();
                }
                rows.Add(row);
            }
            var link = Value(page, "@odata.nextLink");
            next = link.ValueKind switch
            {
                JsonValueKind.Undefined or JsonValueKind.Null => null,
                JsonValueKind.String => link.GetString(),
                _ => throw Unsupported(),
            };
        }
        return [.. rows];
    }

    private static HttpRequestMessage CreateRequest(MailboxGrant grant, HttpMethod method, Uri url, string zone)
    {
        ValidateZone(zone);
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", grant.Tokens.AccessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Add("Prefer", $"outlook.timezone=\"{zone}\", IdType=\"ImmutableId\"");
        return request;
    }

    private static void EnsureSuccess(HttpResponseMessage response, bool write)
    {
        switch (response.StatusCode)
        {
            case HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict:
                throw Stale();
            case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                throw new JobReconnectException("Microsoft denied calendar access. Check the account connection and calendar permissions.");
            case HttpStatusCode.BadRequest or HttpStatusCode.NotImplemented or HttpStatusCode.UnprocessableEntity:
                throw Unsupported();
        }
        if (write && (!response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.Accepted))
        {
            throw new TransientJobException("Outlook did not confirm the calendar change. Review a fresh preview before retrying.",
                "calendar_write_unconfirmed");
        }
        response.EnsureSuccessStatusCode();
    }

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return doc.RootElement.Clone();
    }

    private static JsonElement Value(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(JsonElement row, string name) =>
        Value(row, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static string Id(JsonElement item) => Text(item, "id") is { Length: > 0 } id ? id : throw Unsupported();

    private static bool True(JsonElement row, string name) => Value(row, name).ValueKind == JsonValueKind.True;

    private static bool Appointment(JsonElement item) =>
        Value(item, "attendees") is { ValueKind: JsonValueKind.Array } attendees && attendees.GetArrayLength() == 0
        && True(item, "isOrganizer");

    private static void VerifyTarget(JsonElement item, string id, string type, string? expectedTag)
    {
        if (Id(item) != id || Text(item, "type") != type || !Appointment(item)
            || (expectedTag is not null && ReadTag(item)?.Value != expectedTag))
        {
            throw Stale();
        }
    }

    private static string ETag(JsonElement item)
    {
        var value = Text(item, "@odata.etag");
        if (value is null && Text(item, "changeKey") is { Length: > 0 } key
            && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=' or '_' or '-'))
        {
            value = $"W/\"{key}\"";
        }
        return EntityTagHeaderValue.TryParse(value, out var tag) && tag.Tag != "*" && tag.Tag != "\"\""
            ? tag.ToString() : throw new JobFailedException("calendar_no_version",
                "Microsoft did not provide a version needed to safely change an appointment.");
    }

    private static JobFailedException Stale() => new("calendar_stale",
        "The Outlook calendar or an appointment changed after review. Create a fresh preview.");
    private static JobFailedException Unsupported() => new("calendar_unsupported",
        "Microsoft did not return supported event or recurrence data. These changes cannot be made safely.");
    private static JobFailedException Limit() => new("calendar_limit", "Too many Outlook events matched. Choose a smaller date range.");

    private sealed record Calendar(string Path, string Id, string Name, MailboxGrant Grant);
}
