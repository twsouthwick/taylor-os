using System.Globalization;
using System.Net;
using System.Text;
using System.Xml.Linq;
using TayOs.Accounts;
using static TayOs.Provider.CalDav.CalDavProtocol;

namespace TayOs.Provider.CalDav;

internal sealed record CalDavHome(Uri Principal, Uri Home, string? DisplayName);

internal sealed record CalDavCollection(Uri Href, string Name, string? CTag, string? SyncToken);

/// <summary>Principal and calendar-home discovery (RFC 6764 and RFC 5397) and the home's collections.</summary>
internal static class CalDavDiscovery
{
    private const int MaxCalendars = 100;

    internal static async Task<CalDavHome> DiscoverAsync(HttpClient client, CancellationToken ct)
    {
        var address = client.BaseAddress!;
        Uri[] candidates = [address, new(address, "/.well-known/caldav"), new(address, "/")];
        foreach (var candidate in candidates.DistinctBy(uri => uri.AbsoluteUri))
        {
            DavMultistatus? found;
            try
            {
                (_, found) = await SendAsync(client, "PROPFIND", candidate, 0,
                    Propfind(Dav + "current-user-principal"), ct);
            }
            catch (AccountProviderException ex) when (ex.Failure is AccountProviderFailure.Incomplete or AccountProviderFailure.NotFound)
            {
                // A redirect elsewhere or an unusable candidate; try the next well-known location.
                continue;
            }
            if (found?.Responses.FirstOrDefault() is not { } response
                || Href(response[Dav + "current-user-principal"], response.Href) is not { } principal)
                continue;

            var (_, principalBody) = await SendAsync(client, "PROPFIND", principal, 0,
                Propfind(Cal + "calendar-home-set", Dav + "displayname"), ct);
            if (principalBody?.Responses.FirstOrDefault() is { } details
                && Href(details[Cal + "calendar-home-set"], details.Href) is { } home)
                return new(principal, home, Text(details[Dav + "displayname"]));
        }
        throw new AccountProviderException(AccountProviderFailure.NotFound);
    }

    internal static Task<CalDavCollection[]?> ListCalendarsAsync(HttpClient client, Uri home, CancellationToken ct) =>
        ListCollectionsAsync(client, home, "VEVENT", "Calendar", ct);

    internal static Task<CalDavCollection[]?> ListTaskListsAsync(HttpClient client, Uri home, CancellationToken ct) =>
        ListCollectionsAsync(client, home, "VTODO", "Task list", ct);

    private static async Task<CalDavCollection[]?> ListCollectionsAsync(HttpClient client, Uri home, string component,
        string defaultName, CancellationToken ct)
    {
        var (status, body) = await SendAsync(client, "PROPFIND", home, 1, Propfind(Dav + "resourcetype", Dav + "displayname",
            Cal + "supported-calendar-component-set", CalendarServer + "getctag", Dav + "sync-token"), ct);
        if (status is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            return null;
        if (body is null)
            throw new AccountProviderException(AccountProviderFailure.Incomplete);

        var calendars = new List<CalDavCollection>();
        foreach (var response in body.Responses)
        {
            if (SameResource(response.Href, home) || response[Dav + "resourcetype"]?.Element(Cal + "calendar") is null
                || response[Cal + "supported-calendar-component-set"] is { } components
                && !components.Elements(Cal + "comp").Any(comp => (string?)comp.Attribute("name") == component))
                continue;
            if (calendars.Count == MaxCalendars)
                throw Unreadable("calendar limit");
            calendars.Add(new(response.Href, Text(response[Dav + "displayname"]) ?? defaultName,
                Text(response[CalendarServer + "getctag"], 1024), Text(response[Dav + "sync-token"], 1024)));
        }
        return [.. calendars];
    }

    internal static string Format(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    internal static string BasicAuthorization(string username, string password) =>
        "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));

    internal static XDocument CalendarQuery(DateTimeOffset from, DateTimeOffset until) =>
        Query("VEVENT", new XElement(Cal + "time-range", new XAttribute("start", Format(from)),
            new XAttribute("end", Format(until))));

    internal static XDocument TaskQuery() => Query("VTODO", null);

    private static XDocument Query(string component, XElement? range) =>
        new(new XElement(Cal + "calendar-query", new XAttribute(XNamespace.Xmlns + "D", Dav),
            new XAttribute(XNamespace.Xmlns + "C", Cal),
            Prop(Dav + "getetag", Cal + "calendar-data"),
            new XElement(Cal + "filter",
                new XElement(Cal + "comp-filter", new XAttribute("name", "VCALENDAR"),
                    new XElement(Cal + "comp-filter", new XAttribute("name", component), range)))));

    internal static XDocument SyncCollection(string token) =>
        new(new XElement(Dav + "sync-collection", new XAttribute(XNamespace.Xmlns + "D", Dav),
            new XElement(Dav + "sync-token", token), new XElement(Dav + "sync-level", "1"), Prop(Dav + "getetag")));

    internal static XDocument Multiget(IEnumerable<Uri> hrefs) =>
        new(new XElement(Cal + "calendar-multiget", new XAttribute(XNamespace.Xmlns + "D", Dav),
            new XAttribute(XNamespace.Xmlns + "C", Cal), Prop(Dav + "getetag", Cal + "calendar-data"),
            hrefs.Select(href => new XElement(Dav + "href", href.AbsolutePath))));
}
