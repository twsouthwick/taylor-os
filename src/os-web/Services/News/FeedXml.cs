using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace TayOs.Services.News;

internal sealed record FeedMetadata(string Title, string? SiteUrl);
internal sealed record OpmlEntry(string? Url, string? Group);

internal static class FeedXml
{
    internal const int MaxOpmlEntries = 100;
    private const int MaxDepth = 32;
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";

    internal static FeedMetadata ReadFeed(byte[] xml, Uri url, string? charset = null)
    {
        var root = ReadRoot(xml, charset);
        string title;
        string? link;
        Uri siteBase = url;
        if (root.Name == "rss" && (string?)root.Attribute("version") == "2.0"
            && root.Element("channel") is XElement channel)
        {
            title = Required(channel.Element("title"), "The RSS channel is missing its title.");
            link = Required(channel.Element("link"), "The RSS channel is missing its link.");
            if (channel.Element("description") is null)
            {
                throw new FeedInputException("The RSS channel is missing its description.");
            }
        }
        else if (root.Name == Atom + "feed")
        {
            title = Required(root.Element(Atom + "title"), "The Atom feed is missing its title.");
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

            var alternate = root.Elements(Atom + "link").FirstOrDefault(element =>
                (string?)element.Attribute("rel") is null or "alternate"
                && element.Attribute("href") is not null);
            link = (string?)alternate?.Attribute("href");
            foreach (var element in alternate?.AncestorsAndSelf().Reverse() ?? [])
            {
                if ((string?)element.Attribute(XNamespace.Xml + "base") is { } value
                    && Uri.TryCreate(siteBase, value, out var resolved))
                {
                    siteBase = resolved;
                }
            }
        }
        else
        {
            throw new FeedInputException("The response is not an RSS 2.0 or Atom feed.");
        }

        return new FeedMetadata(Limit(title, 256), SafeSiteUrl(siteBase, link));
    }

    private static string Required(XElement? element, string reason)
    {
        var value = element?.Value.Trim();
        return string.IsNullOrEmpty(value) ? throw new FeedInputException(reason) : value;
    }

    internal static IReadOnlyList<OpmlEntry> ReadOpml(byte[] xml)
    {
        var root = ReadRoot(xml);
        if (root.Name != "opml" || root.Element("body") is not XElement body)
        {
            throw new FeedInputException("Choose an OPML document with a body.");
        }

        var entries = new List<OpmlEntry>();
        Visit(body, null);
        return entries;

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

    private static string? SafeSiteUrl(Uri baseUrl, string? link)
    {
        if (string.IsNullOrWhiteSpace(link) || !Uri.TryCreate(baseUrl, link.Trim(), out var result))
        {
            return null;
        }

        try
        {
            return PublicHttpFetcher.ParseUrl(result.AbsoluteUri).AbsoluteUri;
        }
        catch (FeedInputException)
        {
            return null; // Unusable optional site metadata does not invalidate a feed.
        }
    }
}
