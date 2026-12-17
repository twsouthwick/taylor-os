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

    internal static FeedMetadata ReadFeed(byte[] xml, Uri url)
    {
        var root = ReadRoot(xml);
        string? title;
        string? link;
        Uri siteBase = url;
        if (root.Name == "rss" && (string?)root.Attribute("version") == "2.0"
            && root.Element("channel") is XElement channel)
        {
            title = (string?)channel.Element("title");
            link = (string?)channel.Element("link");
        }
        else if (root.Name == Atom + "feed")
        {
            title = (string?)root.Element(Atom + "title");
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

        title = title?.Trim();
        return new FeedMetadata(
            string.IsNullOrEmpty(title) ? url.IdnHost : Limit(title, 256),
            SafeSiteUrl(siteBase, link));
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

    private static XElement ReadRoot(byte[] xml)
    {
        if (xml.Length > PublicHttpFetcher.MaxBytes)
        {
            throw new FeedInputException("The XML document exceeds 1 MiB.");
        }

        using var stream = new MemoryStream(xml);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = PublicHttpFetcher.MaxBytes
        };
        try
        {
            using (var reader = XmlReader.Create(stream, settings))
            {
                while (reader.Read())
                {
                    if (reader.Depth >= MaxDepth)
                    {
                        throw new FeedInputException($"XML nesting exceeds {MaxDepth} levels.");
                    }
                }
            }

            stream.Position = 0;
            using var treeReader = XmlReader.Create(stream, settings);
            return XDocument.Load(treeReader).Root!;
        }
        catch (XmlException)
        {
            throw new FeedInputException("The document is not valid XML. DTDs and external entities are not allowed.");
        }
    }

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
