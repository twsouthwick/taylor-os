using System.Globalization;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text.Json;
using Microsoft.Graph.Me.Calendars.Item.CalendarView;
using Microsoft.Graph.Models;
using Microsoft.Kiota.Abstractions;

namespace TayOs.Providers.Microsoft;

/// <summary>Reads calendars with the account's token, refreshing a rejected token once.</summary>
internal sealed class GraphCalendarReadFeature(AccountBinding binding, GraphCalendarProvider reader) : ICalendarReadFeature
{
    public Task<ProviderCalendar[]> ReadCalendarsAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken ct) =>
        new CalendarTokenSource(binding.Tokens).ReadWithRetryAsync(token =>
            reader.ReadCalendarsAsync(binding.Grant.Tokens with { AccessToken = token }, from, until, ct), ct);
}

/// <summary>
/// Reads an Outlook account's calendars through Microsoft Graph with read-only requests. The account's
/// <see cref="ICalendarReadFeature"/> calls it with the binding's current token.
/// </summary>
internal sealed class GraphCalendarProvider(HttpClient client, bool isCurrentClient)
{
    private const string CalendarList = "calendar list";
    private const string Events = "events";
    private const string ItemPath = "$.value[*]";
    private const string NextLinkPath = "$['@odata.nextLink']";

    public async Task<ProviderCalendar[]> ReadCalendarsAsync(DelegatedTokens grant, DateTimeOffset from, DateTimeOffset until,
        CancellationToken ct)
    {
        // A grant issued to an earlier app registration can't be used with the current one; the owner must reconnect.
        if (!isCurrentClient)
        {
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        }
        var graph = new GraphSdkSession(client, grant.AccessToken);
        var calendarList = graph.Client.Me.Calendars;
        var calendars = await ReadPagesAsync(graph, CalendarList,
            calendarList.ToGetRequestInformation(config => config.QueryParameters.Select = ["id", "name"]).URI,
            next => next is null
                ? calendarList.GetAsync(config =>
                {
                    config.QueryParameters.Select = ["id", "name"];
                    PreferUtc(config.Headers);
                }, ct)
                : calendarList.WithUrl(next).GetAsync(config => PreferUtc(config.Headers), ct),
            page => page.Value, static calendar => calendar);

        var startDateTime = from.ToString("O", CultureInfo.InvariantCulture);
        var endDateTime = until.ToString("O", CultureInfo.InvariantCulture);
        var result = new List<ProviderCalendar>();
        foreach (var calendar in calendars)
        {
            var id = RequiredString(calendar.Id, "id", CalendarList);
            var name = RequiredString(calendar.Name, "name", CalendarList);
            var view = graph.Client.Me.Calendars[id].CalendarView;
            void Bounded(RequestConfiguration<CalendarViewRequestBuilder.CalendarViewRequestBuilderGetQueryParameters> config)
            {
                config.QueryParameters.StartDateTime = startDateTime;
                config.QueryParameters.EndDateTime = endDateTime;
                config.QueryParameters.Select = EventFields;
                PreferUtc(config.Headers);
            }
            var events = await ReadPagesAsync(graph, Events, view.ToGetRequestInformation(Bounded).URI,
                next => next is null ? view.GetAsync(Bounded, ct)
                    : view.WithUrl(next).GetAsync(config => PreferUtc(config.Headers), ct),
                page => page.Value, ParseEvent);
            result.Add(new(id, name, events.ToArray()));
        }
        return result.ToArray();
    }

    private static readonly string[] EventFields =
        ["id", "iCalUId", "subject", "start", "end", "originalStartTimeZone", "isAllDay", "isCancelled", "showAs", "responseStatus", "webLink", "location"];

    private static void PreferUtc(RequestHeaders headers) =>
        headers.Add("Prefer", "outlook.timezone=\"UTC\"");

    // Follows @odata.nextLink only to the first request's Graph endpoint, once per link. Any unreadable page fails the
    // whole read so a partial list is never returned.
    private static async Task<List<TResult>> ReadPagesAsync<TPage, TItem, TResult>(GraphSdkSession graph, string stage, Uri first,
        Func<string?, Task<TPage?>> getPage, Func<TPage, List<TItem>?> items, Func<TItem, TResult> map)
        where TPage : BaseCollectionPaginationCountResponse
    {
        var results = new List<TResult>();
        var path = GraphSdkSession.CalendarPagingPath(first.AbsolutePath);
        var visited = new HashSet<string>(StringComparer.Ordinal) { path + first.Query };
        string? next = null;
        do
        {
            TPage page;
            JsonElement root;
            try
            {
                (page, root) = await graph.SendAsync(_ => getPage(next));
            }
            catch (GraphPayloadException ex)
            {
                throw new CalendarPayloadException(stage, ex.JsonPath);
            }
            if (!root.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Array)
            {
                throw new CalendarPayloadException(stage, "$.value");
            }
            if (root.TryGetProperty("@odata.nextLink", out var link) && link.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            {
                throw new CalendarPayloadException(stage, NextLinkPath);
            }
            next = page.OdataNextLink;
            if (next is not null)
            {
                var valid = Uri.TryCreate(next, UriKind.Absolute, out var uri) && GraphSdkSession.IsCalendarPagingEndpoint(uri);
                var samePath = valid && GraphSdkSession.CalendarPagingPath(uri!.AbsolutePath) == path;
                if (!samePath || !visited.Add(path + uri!.Query))
                {
                    throw new CalendarPayloadException(stage, NextLinkPath,
                        GraphSdkSession.DescribeContinuation(next, first, repeated: samePath));
                }
            }
            foreach (var item in items(page) ?? [])
            {
                results.Add(map(item));
            }
        } while (next is not null);
        return results;
    }

    internal static CalendarEvent ParseEvent(Event item)
    {
        var start = GetInstant(item.Start, "start");
        var end = GetInstant(item.End, "end");
        var allDay = item.IsAllDay ?? throw new CalendarPayloadException(Events, $"{ItemPath}.isAllDay");
        var zone = allDay && item.OriginalStartTimeZone is { } zoneId ? CalendarAgenda.FindZone(zoneId) : null;
        var hasAllDayDates = allDay && (zone is not null
            || start.TimeOfDay == TimeSpan.Zero && end.TimeOfDay == TimeSpan.Zero);
        // For a shifted all-day event with no usable original zone, keep the instants instead of inventing dates.
        return new(RequiredString(item.Id, "id", Events), item.ICalUId, item.Subject ?? "(No title)", start, end,
            hasAllDayDates ? EventDate(start, zone) : null,
            hasAllDayDates ? EventDate(end, zone) : null,
            WireValue(item.ShowAs) ?? "unknown", WireValue(item.ResponseStatus?.Response) ?? "none",
            item.IsCancelled ?? throw new CalendarPayloadException(Events, $"{ItemPath}.isCancelled"))
        {
            HasUnknownAllDayDates = allDay && !hasAllDayDates,
            WebLink = item.WebLink,
            Location = string.IsNullOrWhiteSpace(item.Location?.DisplayName) ? null : item.Location.DisplayName.Trim()
        };
    }

    // Graph may return the date itself at UTC midnight instead of an instant shifted from local midnight.
    private static DateOnly EventDate(DateTimeOffset instant, TimeZoneInfo? zone) =>
        DateOnly.FromDateTime(instant.TimeOfDay == TimeSpan.Zero || zone is null
            ? instant.UtcDateTime : TimeZoneInfo.ConvertTime(instant, zone).DateTime);

    private static DateTimeOffset GetInstant(DateTimeTimeZone? value, string field)
    {
        var path = $"{ItemPath}.{field}";
        if (value is null)
        {
            throw new CalendarPayloadException(Events, path);
        }
        if (!string.Equals(RequiredString(value.TimeZone, "timeZone", Events, path), "UTC", StringComparison.OrdinalIgnoreCase))
        {
            throw new CalendarPayloadException(Events, $"{path}.timeZone");
        }
        return DateTimeOffset.TryParse(RequiredString(value.DateTime, "dateTime", Events, path), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var instant)
            ? instant : throw new CalendarPayloadException(Events, $"{path}.dateTime");
    }

    // The cached agenda keeps Graph's wire values ("busy", "tentativelyAccepted"), not SDK enum names.
    private static string? WireValue<T>(T? value) where T : struct, Enum =>
        value is { } known
            ? typeof(T).GetField(known.ToString())?.GetCustomAttribute<EnumMemberAttribute>()?.Value ?? known.ToString()
            : null;

    private static string RequiredString(string? value, string field, string stage, string path = ItemPath) =>
        value is { Length: > 0 } ? value : throw new CalendarPayloadException(stage, $"{path}.{field}");
}
