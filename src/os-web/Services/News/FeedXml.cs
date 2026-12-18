using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace TayOs.Services.News;

internal sealed record OpmlEntry(string? Url, string? Group);

internal static partial class FeedXml
{
    internal const int MaxOpmlEntries = 100;
    private const int MaxDepth = 32;
    // Bounds markup scanning; the plain-text excerpt is far shorter.
    private const int MaxHtmlInput = 64 * 1024;
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";

    internal static FeedMetadata ReadFeed(byte[] xml, Uri url, string? charset = null) =>
        ReadMetadata(ReadRoot(xml, charset), url);

    internal static IReadOnlyCollection<FeedItem> ReadItems(byte[] xml, Uri url, string? charset, NewsRequestCredential? credential = null)
    {
        var root = ReadRoot(xml, charset);
        ReadMetadata(root, url, credential);
        var atom = root.Name == Atom + "feed";
        var entries = atom ? root.Elements(Atom + "entry") : root.Element("channel")!.Elements("item");
        var items = new Dictionary<string, FeedItem>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var link = atom ? AtomLink(entry) : entry.Element("link");
            var articleUrl = ResolveLink(url, link, atom ? (string?)link?.Attribute("href") : link?.Value, keepFragment: true, credential);
            var id = (atom ? entry.Element(Atom + "id") : entry.Element("guid"))?.Value.Trim();
            var identity = !string.IsNullOrEmpty(id) ? $"id:{id}" : !atom && articleUrl is not null ? $"link:{articleUrl}" : null;
            if (identity is null)
            {
                continue;
            }

            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
            var title = BoundedText(atom ? entry.Element(Atom + "title") : entry.Element("title"), 256, html: false, credential) ?? "Untitled item";
            // RSS descriptions are entity-encoded HTML; Atom declares HTML with type="html".
            var excerpt = BoundedText(atom ? entry.Element(Atom + "summary") ?? entry.Element(Atom + "content")
                : entry.Element("description"), 1024, html: !atom, credential);
            var date = atom ? entry.Element(Atom + "published")?.Value ?? entry.Element(Atom + "updated")?.Value
                : entry.Element("pubDate")?.Value;
            var publishedAt = ReadDate(date, atom);
            items.TryAdd(key, new FeedItem(key, title, articleUrl, excerpt, publishedAt));
        }

        return items.Values;
    }

    private static DateTimeOffset? ReadDate(string? date, bool atom)
    {
        if (date is null)
        {
            return null;
        }

        if (atom)
        {
            try
            {
                return XmlConvert.ToDateTimeOffset(date.Trim()).ToUniversalTime();
            }
            catch (FormatException)
            {
                return null; // Malformed optional item dates do not invalidate the feed.
            }
        }

        return DateTimeOffset.TryParseExact(date.Trim(), ["r", "ddd, d MMM yyyy HH:mm:ss zzz", "d MMM yyyy HH:mm:ss zzz"],
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed : null;
    }

    private static FeedMetadata ReadMetadata(XElement root, Uri url, NewsRequestCredential? credential = null)
    {
        if (root.Name == "rss" && (string?)root.Attribute("version") == "2.0"
            && root.Element("channel") is XElement channel)
        {
            var title = Required(channel.Element("title"), "The RSS channel is missing its title.");
            var link = Required(channel.Element("link"), "The RSS channel is missing its link.");
            credential?.CheckParsedText(title);
            if (channel.Element("description") is null)
            {
                throw new FeedInputException("The RSS channel is missing its description.");
            }

            return new FeedMetadata(Limit(title, 256), SafeSiteUrl(url, link, credential: credential));
        }
        else if (root.Name == Atom + "feed")
        {
            var title = Required(root.Element(Atom + "title"), "The Atom feed is missing its title.");
            credential?.CheckParsedText(title);
            Required(root.Element(Atom + "id"), "The Atom feed is missing its id.");
            var updated = Required(root.Element(Atom + "updated"), "The Atom feed is missing its updated time.");
            try
            {
                XmlConvert.ToDateTimeOffset(updated);
            }
            catch (FormatException)
            {
                throw new FeedInputException("The Atom feed has an invalid updated time.");
            }

            var alternate = AtomLink(root);
            return new FeedMetadata(Limit(title, 256), ResolveLink(url, alternate, (string?)alternate?.Attribute("href"), credential: credential));
        }

        throw new FeedInputException("The response is not an RSS 2.0 or Atom feed.");
    }

    private static XElement? AtomLink(XElement parent) =>
        parent.Elements(Atom + "link").FirstOrDefault(element =>
            (string?)element.Attribute("rel") is null or "alternate" && element.Attribute("href") is not null);

    private static string? ResolveLink(Uri url, XElement? link, string? value, bool keepFragment = false,
        NewsRequestCredential? credential = null)
    {
        foreach (var element in link?.AncestorsAndSelf().Reverse() ?? [])
        {
            if ((string?)element.Attribute(XNamespace.Xml + "base") is { } baseValue
                && Uri.TryCreate(url, baseValue, out var resolved))
            {
                url = resolved;
            }
        }

        return SafeSiteUrl(url, value, keepFragment, credential);
    }

    private static string? BoundedText(XElement? element, int length, bool html, NewsRequestCredential? credential)
    {
        if (element is null)
        {
            return null;
        }

        var text = html || string.Equals((string?)element.Attribute("type"), "html", StringComparison.OrdinalIgnoreCase)
            ? HtmlToText(Limit(element.Value, MaxHtmlInput))
            : Whitespace().Replace(element.Value, " ").Trim();
        credential?.CheckParsedText(text);
        return text.Length == 0 ? null : Limit(text, length);
    }

    // Tags are removed before entities are decoded, so encoded markup such as "&lt;p&gt;" stays literal text.
    internal static string HtmlToText(string html)
    {
        var text = HiddenHtml().Replace(html, " ");
        text = HtmlTag().Replace(text, " ");
        return Whitespace().Replace(WebUtility.HtmlDecode(text), " ").Trim();
    }

    [GeneratedRegex(@"<!--.*?-->|<(script|style)\b[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, 1000)]
    private static partial Regex HiddenHtml();

    [GeneratedRegex(@"<[^>]*>", RegexOptions.None, 1000)]
    private static partial Regex HtmlTag();

    [GeneratedRegex(@"\s+", RegexOptions.None, 1000)]
    private static partial Regex Whitespace();

    private static string Required(XElement? element, string reason)
    {
        var value = element?.Value.Trim();
        return string.IsNullOrEmpty(value) ? throw new FeedInputException(reason) : value;
    }

    internal static IReadOnlyList<OpmlEntry> ReadOpml(byte[] xml) => ReadOpmlDocument(xml).Entries;

    /// <summary>Reads an OPML document's optional head title and its feed entries.</summary>
    internal static (string? Title, IReadOnlyList<OpmlEntry> Entries) ReadOpmlDocument(byte[] xml, string? charset = null)
    {
        var root = ReadRoot(xml, charset);
        if (root.Name != "opml" || root.Element("body") is not XElement body)
        {
            throw new FeedInputException("Choose an OPML document with a body.");
        }

        var title = Whitespace().Replace(root.Element("head")?.Element("title")?.Value ?? "", " ").Trim();
        var entries = new List<OpmlEntry>();
        Visit(body, null);
        return (title.Length == 0 ? null : Limit(title, 256), entries);

        void Visit(XElement container, string? group)
        {
            foreach (var outline in container.Elements("outline"))
            {
                var url = (string?)outline.Attribute("xmlUrl");
                var children = outline.Elements("outline");
                var type = (string?)outline.Attribute("type");
                if (url is not null || (!children.Any() && !string.Equals(type, "folder", StringComparison.OrdinalIgnoreCase)))
                {
                    if (entries.Count == MaxOpmlEntries)
                    {
                        throw new FeedInputException($"An OPML file can contain at most {MaxOpmlEntries} feed entries.");
                    }
                    entries.Add(new OpmlEntry(url, group));
                }

                if (children.Any())
                {
                    var label = ((string?)outline.Attribute("text") ?? (string?)outline.Attribute("title"))?.Trim();
                    Visit(outline, url is null && !string.IsNullOrEmpty(label) ? Limit(label, 256) : group);
                }
            }
        }
    }

    private static XElement ReadRoot(byte[] xml, string? charset = null)
    {
        if (xml.Length > PublicHttpFetcher.MaxBytes)
        {
            throw new FeedInputException("The XML document exceeds 1 MiB.");
        }

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = PublicHttpFetcher.MaxBytes
        };

        // RFC 7303: a BOM wins, then the HTTP charset, then the XML declaration (default UTF-8).
        Func<XmlReader> open = () => XmlReader.Create(new MemoryStream(xml), settings);
        if (!string.IsNullOrWhiteSpace(charset) && !HasByteOrderMark(xml))
        {
            Encoding encoding;
            try
            {
                encoding = Encoding.GetEncoding(charset.Trim().Trim('"'),
                    EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            }
            catch (ArgumentException)
            {
                throw new FeedInputException("The feed uses an unsupported character set.");
            }

            open = () => XmlReader.Create(
                new StreamReader(new MemoryStream(xml), encoding, detectEncodingFromByteOrderMarks: false), settings);
        }

        try
        {
            using (var reader = open())
            {
                while (reader.Read())
                {
                    if (reader.Depth >= MaxDepth)
                    {
                        throw new FeedInputException($"XML nesting exceeds {MaxDepth} levels.");
                    }
                }
            }

            using var treeReader = open();
            return XDocument.Load(treeReader).Root!;
        }
        catch (DecoderFallbackException)
        {
            throw new FeedInputException("The feed is not valid text in its declared character set.");
        }
        catch (XmlException)
        {
            throw new FeedInputException("The document is not valid XML. DTDs and external entities are not allowed.");
        }
    }

    private static bool HasByteOrderMark(byte[] xml) =>
        xml.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])
        || xml.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF])
        || xml.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]);

    internal static string Limit(string text, int length) =>
        text.Length <= length ? text : text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];

    private static string? SafeSiteUrl(Uri baseUrl, string? link, bool keepFragment = false,
        NewsRequestCredential? credential = null)
    {
        if (string.IsNullOrWhiteSpace(link) || !Uri.TryCreate(baseUrl, link.Trim(), out var result))
        {
            return null;
        }

        credential?.CheckParsedLink(result);
        Uri safe;
        try
        {
            safe = PublicHttpFetcher.ParseUrl(result.AbsoluteUri);
        }
        catch (FeedInputException)
        {
            return null; // Unusable optional site metadata does not invalidate a feed.
        }
        credential?.CheckParsedLink(safe);
        // Article fragments distinguish items on one page; fetch URLs stay normalized without them.
        var article = keepFragment ? safe.AbsoluteUri + result.Fragment : safe.AbsoluteUri;
        return article.Length <= 2048 ? article : null;
    }
}
