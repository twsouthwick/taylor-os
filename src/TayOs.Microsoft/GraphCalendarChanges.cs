using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Graph.Me.Calendars.Item.Events;
using Microsoft.Graph.Models;
using Microsoft.Kiota.Abstractions;
using TayOs.Models;

namespace TayOs.Providers.Microsoft;

/// <summary>
/// Outlook calendar preview and changes. Every request is built with the Microsoft Graph SDK's request builders and sent
/// through its request adapter; responses are read as JSON so preview, version and recurrence checks see exactly what
/// Graph returned. Writes are sent once and never re-sent by the SDK.
/// </summary>
internal sealed partial class GraphCalendarChanges(HttpClient client)
{
    private const int EventLimit = 500;
    private const int ScanLimit = 5000;
    private const string SourceProperty = "String {6d3f2a8e-5b7c-4e19-9a42-1c8b7e0f3d55} Name CalendarUtilitiesSource";
    private const string SourceIdProperty = "String {6d3f2a8e-5b7c-4e19-9a42-1c8b7e0f3d55} Name CalendarUtilitiesSourceEventId";
    private const string TagExpansion = $"singleValueExtendedProperties($filter=id eq '{SourceProperty}')";
    private const string Fields = "id,type,subject,start,end,isAllDay,isCancelled,originalStartTimeZone,"
        + "location,showAs,sensitivity,attendees,isOrganizer,changeKey,seriesMasterId,originalStart,occurrenceId,recurrence";
    private const string SafetyFields = "id,type,attendees,isOrganizer,changeKey,seriesMasterId,originalStart,occurrenceId,isCancelled,start,end";
    private const string MasterFields = Fields + ",exceptionOccurrences,cancelledOccurrences";

    public async Task<CalendarChangeSet> PreviewAsync(CalendarChangeRequest request, GraphCalendarAccess destination,
        GraphCalendarAccess? source, CancellationToken ct)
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
            throw new CalendarChangeFailureException("same_calendar", "Choose a different destination calendar.");
        }
        var origin = await ReadCalendar(request.Source, source, writable: false, ct);
        return await PreviewImport(origin, target, from, until, request.RemoveMissing, ct);
    }

    public async Task<string?> ApplyAsync(CalendarSelection destination, GraphCalendarAccess grant, CalendarChange change,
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
            Segment(id);
        }
        else if (masterId is not null || change.ExpectedTag is not null || change.ETag is not null)
        {
            throw Stale();
        }

        var events = Events(calendar);
        var isDelete = change.Body is null;
        var message = Prepare(isCreate ? events.ToPostRequestInformation(new Event())
            : isDelete ? events[id].ToDeleteRequestInformation() : events[id].ToPatchRequestInformation(new Event()), "UTC");
        if (etag is not null)
        {
            message.Headers.Add("If-Match", EntityTagHeaderValue.Parse(etag).ToString());
        }
        if (change.Body is { } body)
        {
            ValidateWriteBody(body, isCreate, change.Series, masterId is not null);
            // The approved JSON is sent byte for byte rather than re-serialized from an SDK model.
            message.SetStreamContent(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(body)), "application/json");
        }

        await using var guard = await beforeWrite(ct);
        ct.ThrowIfCancellationRequested();
        using var response = await calendar.Graph.SendRawAsync(message, CancellationToken.None);
        EnsureSuccess(response, write: true);
        if (response.StatusCode == HttpStatusCode.NoContent && !isCreate)
        {
            return null;
        }
        if (isDelete)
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

    private async Task<Calendar> ReadCalendar(CalendarSelection selection, GraphCalendarAccess grant, bool writable,
        CancellationToken ct)
    {
        ValidateGrant(selection, grant);
        var graph = new GraphSdkSession(client, grant.AccessToken);
        var data = await Get(graph, graph.Client.Me.Calendars[Segment(selection.CalendarId)]
            .ToGetRequestInformation(config => config.QueryParameters.Select = ["id", "name", "canEdit"]), "UTC", ct);
        if (Text(data, "id") != selection.CalendarId)
        {
            throw Stale();
        }
        if (writable && !True(data, "canEdit"))
        {
            throw new CalendarChangeFailureException("calendar_read_only", "The destination Outlook calendar is not writable.");
        }
        return new(graph, selection.CalendarId, Text(data, "name") ?? "Unnamed calendar", grant);
    }

    private static void ValidateGrant(CalendarSelection selection, GraphCalendarAccess grant)
    {
        if (selection.Connection != grant.ConnectionId || string.IsNullOrEmpty(grant.ProviderAccountId))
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
            throw new CalendarChangeFailureException("calendar_range",
                $"Choose a UTC date range of 1 to {CalendarChangeRequest.MaxDays} days.");
        }
    }

    // The SDK escapes path segments; this rejects IDs that are not a single, plain segment.
    private static string Segment(string id) =>
        string.IsNullOrEmpty(id) || id is "." or ".." || id.Any(char.IsControl) ? throw Stale() : id;

    private static string Format(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);

    private static string[] Select(string fields) => fields.Split(',');

    private static string[]? Expand(string? expand) => expand is null ? null : [expand];

    private static EventsRequestBuilder Events(Calendar calendar) =>
        calendar.Graph.Client.Me.Calendars[calendar.Id].Events;

    private static RequestInformation View(Calendar calendar, DateTimeOffset from, DateTimeOffset until, string? expand = null) =>
        calendar.Graph.Client.Me.Calendars[calendar.Id].CalendarView.ToGetRequestInformation(config =>
        {
            config.QueryParameters.StartDateTime = Format(from);
            config.QueryParameters.EndDateTime = Format(until);
            config.QueryParameters.Top = 100;
            config.QueryParameters.Select = Select(Fields);
            config.QueryParameters.Expand = Expand(expand);
        });

    private static RequestInformation EventList(Calendar calendar, string fields, string? expand = null) =>
        Events(calendar).ToGetRequestInformation(config =>
        {
            config.QueryParameters.Top = 100;
            config.QueryParameters.Select = Select(fields);
            config.QueryParameters.Expand = Expand(expand);
        });

    private static RequestInformation EventRead(Calendar calendar, string id, string fields, string? expand = null) =>
        Events(calendar)[Segment(id)].ToGetRequestInformation(config =>
        {
            config.QueryParameters.Select = Select(fields);
            config.QueryParameters.Expand = Expand(expand);
        });

    private async Task<JsonElement> ReadEvent(Calendar calendar, string id, string fields, CancellationToken ct,
        string zone = "UTC", string? expand = null)
    {
        var data = await Get(calendar.Graph, EventRead(calendar, id, fields, expand), zone, ct);
        return Text(data, "id") == id ? data : throw Stale();
    }

    private static async Task<JsonElement> Get(GraphSdkSession graph, RequestInformation request, string zone, CancellationToken ct)
    {
        using var response = await graph.SendRawAsync(Prepare(request, zone), ct);
        EnsureSuccess(response, write: false);
        return await ReadJson(response, ct);
    }

    // Follows @odata.nextLink only to the first request's endpoint (or an allowed alternate), once per link.
    private static async Task<JsonElement[]> Pages(Calendar calendar, RequestInformation first, string zone, int limit,
        CancellationToken ct, string? expectedPath = null, string? alternatePath = null)
    {
        var path = GraphSdkSession.CalendarPagingPath(expectedPath ?? first.URI.AbsolutePath);
        var alternate = alternatePath is null ? null : GraphSdkSession.CalendarPagingPath(alternatePath);
        // A continuation passed as first (recurrence exceptions) isn't the expected resource; describe the expected path.
        var expected = expectedPath is null ? first.URI : new UriBuilder(first.URI) { Path = expectedPath, Query = "" }.Uri;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<JsonElement>();
        for (var request = first; request is not null;)
        {
            var uri = request.URI;
            var valid = GraphSdkSession.IsCalendarPagingEndpoint(uri);
            var pagePath = valid ? GraphSdkSession.CalendarPagingPath(uri.AbsolutePath) : null;
            var samePath = pagePath is not null && (pagePath == path || pagePath == alternate);
            if (samePath && visited.Count >= ScanLimit)
            {
                throw Paging("the calendar has too many pages");
            }
            if (!samePath || !visited.Add(pagePath + uri.Query))
            {
                throw Paging(GraphSdkSession.DescribeContinuation(uri.OriginalString, expected, repeated: samePath));
            }
            var page = await Get(calendar.Graph, request, zone, ct);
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
            request = link.ValueKind switch
            {
                JsonValueKind.Undefined or JsonValueKind.Null => null,
                JsonValueKind.String => Continuation(link.GetString()!),
                _ => throw Unsupported(),
            };
        }
        return [.. rows];
    }

    // Pages validates the host and path before sending the request.
    private static RequestInformation Continuation(string link) =>
        Uri.TryCreate(link, UriKind.Absolute, out var uri)
            ? GraphSdkSession.Get(uri) : throw Paging("the link is not an absolute URL");

    private static RequestInformation Prepare(RequestInformation request, string zone)
    {
        ValidateZone(zone);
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
                throw new CalendarChangeFailureException("reconnect",
                    "Microsoft denied calendar access. Check the account connection and calendar permissions.",
                    CalendarChangeFailureKind.ReconnectRequired);
            case HttpStatusCode.BadRequest or HttpStatusCode.NotImplemented or HttpStatusCode.UnprocessableEntity:
                throw Unsupported();
        }
        if (write && (!response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.Accepted))
        {
            throw new CalendarChangeFailureException("calendar_write_unconfirmed",
                "Outlook did not confirm the calendar change. Review a fresh preview before retrying.",
                CalendarChangeFailureKind.OutcomeUnconfirmed);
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
            ? tag.ToString() : throw new CalendarChangeFailureException("calendar_no_version",
                "Microsoft did not provide a version needed to safely change an appointment.");
    }

    private static CalendarChangeFailureException Stale() => new("calendar_stale",
        "The Outlook calendar or an appointment changed after review. Create a fresh preview.");
    private static CalendarChangeFailureException Unsupported() => new("calendar_unsupported",
        "Microsoft did not return supported event or recurrence data. These changes cannot be made safely.");
    private static CalendarChangeFailureException Paging(string detail) =>
        new("calendar_paging", $"Microsoft returned an invalid calendar continuation: {detail}.");
    private static CalendarChangeFailureException Limit() =>
        new("calendar_limit", "Too many Outlook events matched. Choose a smaller date range.");

    private sealed record Calendar(GraphSdkSession Graph, string Id, string Name, GraphCalendarAccess Grant);
}

/// <summary>One Outlook account's calendar access for a request: its connection, its Graph account and a current token.</summary>
internal sealed record GraphCalendarAccess(string ConnectionId, string ProviderAccountId, string AccessToken)
{
    public override string ToString() => nameof(GraphCalendarAccess);
}

/// <summary>Outlook calendar changes for one bound account. The account context owns the token and its refresh.</summary>
internal sealed class GraphCalendarWriteFeature(IAccountFeatureContext context, string providerAccountId,
    GraphCalendarChanges changes) : ICalendarWriteFeature
{
    public async Task<CalendarChangeSet> PreviewAsync(CalendarChangeRequest request, ICalendarWriteFeature? source,
        CancellationToken ct)
    {
        // An import reads its source through Graph as well, so the source must be an Outlook account that allows changes.
        if (source is not (null or GraphCalendarWriteFeature))
        {
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        }
        var destination = await AccessAsync(ct);
        var origin = source is GraphCalendarWriteFeature graph
            ? ReferenceEquals(graph, this) ? destination : await graph.AccessAsync(ct)
            : null;
        return await changes.PreviewAsync(request, destination, origin, ct);
    }

    public async Task<string?> ApplyAsync(CalendarSelection destination, CalendarChange change,
        IReadOnlyDictionary<string, string> created, Func<CancellationToken, Task<IAsyncDisposable>> beforeWrite,
        CancellationToken ct) =>
        await changes.ApplyAsync(destination, await AccessAsync(ct), change, created, beforeWrite, ct);

    private async Task<GraphCalendarAccess> AccessAsync(CancellationToken ct)
    {
        // A grant issued to an earlier app registration can't be used with the current one; the owner must reconnect.
        if (!context.IsCurrentClient)
        {
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        }
        return new(context.Host.Alias, providerAccountId, await context.Tokens.GetAsync(ct));
    }
}
