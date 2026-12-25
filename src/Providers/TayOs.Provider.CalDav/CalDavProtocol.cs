using System.Globalization;
using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using TayOs.Accounts;
using TayOs.Calendar;

namespace TayOs.Provider.CalDav;

internal sealed record DavResponse(Uri Href, int? Status, IReadOnlyDictionary<XName, XElement> Properties)
{
    public XElement? this[XName name] => Properties.GetValueOrDefault(name);
}

internal sealed record DavMultistatus(DavResponse[] Responses, string? SyncToken);

/// <summary>
/// WebDAV (RFC 4918), CalDAV (RFC 4791) and collection sync (RFC 6578) requests over the account's checked client.
/// XML goes through System.Xml with DTDs prohibited; iCalendar payloads go to Ical.Net.
/// </summary>
internal static class CalDavProtocol
{
    internal static readonly XNamespace Dav = "DAV:";
    internal static readonly XNamespace Cal = "urn:ietf:params:xml:ns:caldav";
    internal static readonly XNamespace CalendarServer = "http://calendarserver.org/ns/";
    private const int MaxResponses = 10_000;

    internal static XElement Prop(params XName[] names) => new(Dav + "prop", names.Select(name => new XElement(name)));

    internal static XDocument Propfind(params XName[] names) =>
        new(new XElement(Dav + "propfind", new XAttribute(XNamespace.Xmlns + "D", Dav),
            new XAttribute(XNamespace.Xmlns + "C", Cal), new XAttribute(XNamespace.Xmlns + "CS", CalendarServer), Prop(names)));

    /// <summary>Sends one DAV request. The body is null when the server didn't answer with a multistatus.</summary>
    internal static async Task<(HttpStatusCode Status, DavMultistatus? Body)> SendAsync(HttpClient client, string method,
        Uri target, int depth, XDocument body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), target)
        {
            Content = new StringContent(body.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "application/xml")
        };
        request.Headers.Add("Depth", depth.ToString(CultureInfo.InvariantCulture));
        try
        {
            using var response = await client.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new AccountProviderException(AccountProviderFailure.Throttled);
            // 501 means this resource doesn't support the method, so callers can try another location or a full read.
            if ((int)response.StatusCode >= 500 && response.StatusCode != HttpStatusCode.NotImplemented)
                throw new AccountProviderException(AccountProviderFailure.Transient);
            if (response.StatusCode != HttpStatusCode.MultiStatus)
                return (response.StatusCode, null);
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            return (response.StatusCode, Parse(stream, response.RequestMessage?.RequestUri ?? target));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new AccountProviderException(AccountProviderFailure.Transient);
        }
    }

    internal static DavMultistatus Parse(Stream body, Uri requestUri)
    {
        XDocument document;
        try
        {
            using var reader = XmlReader.Create(body, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                MaxCharactersInDocument = 64L * 1024 * 1024
            });
            document = XDocument.Load(reader);
        }
        catch (XmlException)
        {
            // Parser messages can quote the response; keep them out of the exception.
            throw Unreadable("multistatus");
        }

        if (document.Root?.Name != Dav + "multistatus")
            throw Unreadable("multistatus");
        var responses = new List<DavResponse>();
        foreach (var item in document.Root.Elements(Dav + "response"))
        {
            if (responses.Count == MaxResponses)
                throw Unreadable("response limit");
            if (item.Element(Dav + "href")?.Value.Trim() is not { Length: > 0 } href
                || !Uri.TryCreate(requestUri, href, out var address))
                throw Unreadable("href");
            var properties = new Dictionary<XName, XElement>();
            foreach (var propstat in item.Elements(Dav + "propstat").Where(propstat => Status(propstat) is >= 200 and < 300))
            {
                foreach (var property in propstat.Element(Dav + "prop")?.Elements() ?? [])
                    properties.TryAdd(property.Name, property);
            }
            responses.Add(new(address, Status(item), properties));
        }
        var token = document.Root.Element(Dav + "sync-token")?.Value.Trim();
        return new([.. responses], string.IsNullOrEmpty(token) ? null : token);
    }

    internal static Uri? Href(XElement? property, Uri requestUri) =>
        property?.Element(Dav + "href")?.Value.Trim() is { Length: > 0 } href && Uri.TryCreate(requestUri, href, out var address)
            ? address : null;

    internal static string? Text(XElement? property, int maxLength = 256) =>
        property?.Value.Trim() is { Length: > 0 } text && text.Length <= maxLength && !text.Any(char.IsControl) ? text : null;

    internal static string Key(Uri address) => address.GetLeftPart(UriPartial.Authority).ToLowerInvariant()
        + address.GetComponents(UriComponents.Path | UriComponents.KeepDelimiter, UriFormat.UriEscaped).TrimEnd('/');

    internal static bool SameResource(Uri left, Uri right) => Key(left) == Key(right);

    private static int? Status(XElement element) =>
        element.Element(Dav + "status")?.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, var code, ..]
            && int.TryParse(code, NumberStyles.None, CultureInfo.InvariantCulture, out var status) ? status : null;

    internal static CalendarPayloadException Unreadable(string stage) => new(stage, "DAV:multistatus");
}
