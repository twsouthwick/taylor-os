using System.Globalization;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text.Json;
using Microsoft.Graph.Models;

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

internal sealed class GraphCalendarProvider(HttpClient client,
    [FromKeyedServices(SyncCalendarJobHandler.GrantRefreshClientName)] HttpClient refreshClient, ConnectedAccountSettings settings,
    IDelegatedTokenRefresher tokenRefresher, TimeProvider clock)
    : IOutlookCalendarProvider
{
    private const string CalendarList = "calendar list";
    private const string Events = "events";
    private const string ItemPath = "$.value[*]";
    private const string NextLinkPath = "$['@odata.nextLink']";

    public Task<DelegatedTokens> RefreshGrantAsync(EmailMailbox mailbox, DelegatedTokens grant, CancellationToken ct)
    {
        var registration = settings.Find(ConnectedAccountSettings.Graph);
        if (registration is null || string.IsNullOrEmpty(grant.RefreshToken))
        {
            throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
        }

        return tokenRefresher.RefreshAsync(refreshClient, registration, grant, clock.GetUtcNow(), ct);
    }

    public async Task<OutlookCalendar[]> ReadCalendarsAsync(EmailMailbox mailbox, DelegatedTokens grant,
        DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
    {
        if (settings.Find(ConnectedAccountSettings.Graph) is not { } registration || registration.ClientId != grant.ClientId)
        {
            throw new EmailProviderException(EmailProviderFailure.ReconnectRequired);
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
            page => page.Value);

        var startDateTime = from.ToString("O", CultureInfo.InvariantCulture);
        var endDateTime = until.ToString("O", CultureInfo.InvariantCulture);
        var result = new List<OutlookCalendar>();
        foreach (var calendar in calendars)
        {
            var id = RequiredString(calendar.Id, "id", CalendarList);
            var name = RequiredString(calendar.Name, "name", CalendarList);
            var view = graph.Client.Me.Calendars[id].CalendarView;
            void Bounded(Microsoft.Kiota.Abstractions.RequestConfiguration<
                Microsoft.Graph.Me.Calendars.Item.CalendarView.CalendarViewRequestBuilder.CalendarViewRequestBuilderGetQueryParameters> config)
            {
                config.QueryParameters.StartDateTime = startDateTime;
                config.QueryParameters.EndDateTime = endDateTime;
                config.QueryParameters.Select = EventFields;
                PreferUtc(config.Headers);
            }
            var events = await ReadPagesAsync(graph, Events, view.ToGetRequestInformation(Bounded).URI,
                next => next is null ? view.GetAsync(Bounded, ct)
                    : view.WithUrl(next).GetAsync(config => PreferUtc(config.Headers), ct),
                page => page.Value);
            result.Add(new(id, name, events.Select(ParseEvent).ToArray()));
        }
        return result.ToArray();
    }

    private static readonly string[] EventFields =
        ["id", "iCalUId", "subject", "start", "end", "originalStartTimeZone", "isAllDay", "isCancelled", "showAs", "responseStatus"];

    private static void PreferUtc(Microsoft.Kiota.Abstractions.RequestHeaders headers) =>
        headers.Add("Prefer", "outlook.timezone=\"UTC\"");

    // Follows @odata.nextLink only to the first request's Graph endpoint, once per link. Any unreadable page fails the
    // whole read so a partial list is never returned.
    private static async Task<List<TItem>> ReadPagesAsync<TPage, TItem>(GraphSdkSession graph, string stage, Uri first,
        Func<string?, Task<TPage?>> getPage, Func<TPage, List<TItem>?> items)
        where TPage : BaseCollectionPaginationCountResponse
    {
        var results = new List<TItem>();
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
                throw new OutlookCalendarPayloadException(stage, ex.JsonPath);
            }
            if (!root.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Array)
            {
                throw new OutlookCalendarPayloadException(stage, "$.value");
            }
            if (root.TryGetProperty("@odata.nextLink", out var link) && link.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            {
                throw new OutlookCalendarPayloadException(stage, NextLinkPath);
            }
            results.AddRange(items(page) ?? []);
            next = page.OdataNextLink;
            if (next is not null && (!Uri.TryCreate(next, UriKind.Absolute, out var uri) || !GraphSdkSession.IsGraphEndpoint(uri)
                || uri.Fragment.Length != 0 || GraphSdkSession.CalendarPagingPath(uri.AbsolutePath) != path
                || !visited.Add(path + uri.Query)))
            {
                throw new OutlookCalendarPayloadException(stage, NextLinkPath);
            }
        } while (next is not null);
        return results;
    }

    internal static CalendarEvent ParseEvent(Event item)
    {
        var start = GetInstant(item.Start, "start");
        var end = GetInstant(item.End, "end");
        var allDay = item.IsAllDay ?? throw new OutlookCalendarPayloadException(Events, $"{ItemPath}.isAllDay");
        var zone = allDay && item.OriginalStartTimeZone is { } zoneId ? CalendarAgenda.FindZone(zoneId) : null;
        var hasAllDayDates = allDay && (zone is not null
            || start.TimeOfDay == TimeSpan.Zero && end.TimeOfDay == TimeSpan.Zero);
        // For a shifted all-day event with no usable original zone, keep the instants instead of inventing dates.
        return new(RequiredString(item.Id, "id", Events), item.ICalUId, item.Subject ?? "(No title)", start, end,
            hasAllDayDates ? EventDate(start, zone) : null,
            hasAllDayDates ? EventDate(end, zone) : null,
            WireValue(item.ShowAs) ?? "unknown", WireValue(item.ResponseStatus?.Response) ?? "none",
            item.IsCancelled ?? throw new OutlookCalendarPayloadException(Events, $"{ItemPath}.isCancelled"))
        {
            HasUnknownAllDayDates = allDay && !hasAllDayDates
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
            throw new OutlookCalendarPayloadException(Events, path);
        }
        if (!string.Equals(RequiredString(value.TimeZone, "timeZone", Events, path), "UTC", StringComparison.OrdinalIgnoreCase))
        {
            throw new OutlookCalendarPayloadException(Events, $"{path}.timeZone");
        }
        return DateTimeOffset.TryParse(RequiredString(value.DateTime, "dateTime", Events, path), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var instant)
            ? instant : throw new OutlookCalendarPayloadException(Events, $"{path}.dateTime");
    }

    // The cached agenda keeps Graph's wire values ("busy", "tentativelyAccepted"), not SDK enum names.
    private static string? WireValue<T>(T? value) where T : struct, Enum =>
        value is { } known
            ? typeof(T).GetField(known.ToString())?.GetCustomAttribute<EnumMemberAttribute>()?.Value ?? known.ToString()
            : null;

    private static string RequiredString(string? value, string field, string stage, string path = ItemPath) =>
        value is { Length: > 0 } ? value : throw new OutlookCalendarPayloadException(stage, $"{path}.{field}");
}
