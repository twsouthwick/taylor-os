using System.Globalization;
using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace TayOs.Services.News;

internal static class ArticleReader
{
    internal const int MaxTextLength = 32_768;
    private const string Noise =
        "script,style,noscript,template,svg,iframe,nav,aside,footer,form,dialog,[role=dialog],[aria-hidden=true],[hidden]";

    internal static async Task<SourceArticle> ReadAsync(PublicHttpFetcher fetcher, string? url, string? excerpt,
        CancellationToken ct)
    {
        var hasExcerpt = !string.IsNullOrWhiteSpace(excerpt);
        if (url is null)
        {
            return Fallback(hasExcerpt, "The feed did not provide a usable article link.");
        }

        try
        {
            var response = await fetcher.FetchAsync(PublicHttpFetcher.ParseUrl(url), ct);
            return await ExtractAsync(response, excerpt, hasExcerpt, ct);
        }
        catch (FeedInputException ex) when (ex.Status is 401 or 402)
        {
            return SignIn();
        }
        catch (FeedInputException ex)
        {
            return Fallback(hasExcerpt, ex.Message.Replace("The feed", "The article", StringComparison.Ordinal))
                with { Retryable = ex.IsTransient };
        }
    }

    private static async Task<SourceArticle> ExtractAsync(FeedResponse response, string? excerpt, bool hasExcerpt,
        CancellationToken ct)
    {
        if (response.Partial)
        {
            return Fallback(hasExcerpt, "The publisher returned only part of the page.");
        }

        if (response.MediaType is not ("text/html" or "application/xhtml+xml"))
        {
            return Fallback(hasExcerpt, "The publisher did not return an HTML article.");
        }

        // A standalone parser has no resource loader or scripting runtime.
        var parser = new HtmlParser(new HtmlParserOptions { IsScripting = false, IsKeepingSourceReferences = true });
        var html = Decode(response.Body, response.Charset);
        using var document = await parser.ParseDocumentAsync(html, ct);
        var headings = $"{document.Title} {document.QuerySelector("h1")?.TextContent}".ToLowerInvariant();
        if (response.FinalUrl.Segments.Any(segment => segment.Trim('/').ToLowerInvariant() is
                "login" or "log-in" or "signin" or "sign-in" or "authenticate" or "oauth" or "sso")
            || document.QuerySelector("input[type=password]") is not null
            || ContainsAny(headings, "sign in to", "log in to", "login required", "subscribe to continue", "subscriber-only")
            || document.QuerySelector("[itemprop=isAccessibleForFree][content=false], [data-paywall=true]") is not null)
        {
            return SignIn();
        }

        var gate = string.Join(' ', document.QuerySelectorAll(
                "dialog,[role=dialog],[aria-modal=true],#challenge-form,#cf-challenge-running,[data-testid=paywall]")
            .Where(element => !element.HasAttribute("hidden") && element.GetAttribute("aria-hidden") != "true")
            .Select(element => element.TextContent)).ToLowerInvariant();
        if (ContainsAny(gate, "sign in", "log in", "subscribe to read"))
        {
            return SignIn();
        }
        if (ContainsAny($"{headings} {gate}", "accept cookies", "cookie consent", "before you continue", "just a moment",
                "verify you are human", "checking your browser", "access denied", "enable javascript")
            || document.QuerySelector("meta[http-equiv=refresh i],#challenge-form,#cf-challenge-running") is not null)
        {
            return Fallback(hasExcerpt, "A cookie wall or interstitial prevented reading the article.");
        }

        foreach (var element in document.QuerySelectorAll(Noise))
        {
            element.Remove();
        }

        var main = document.QuerySelector("[itemprop=articleBody]") ?? document.QuerySelector("article")
            ?? document.QuerySelector("main,[role=main]");
        if (main is null)
        {
            return Fallback(hasExcerpt, "No readable main article was found.");
        }

        var title = Clean(Meta(document, "property", "og:title") ?? main.QuerySelector("h1")?.TextContent ?? document.Title);
        var author = Clean(Meta(document, "name", "author") ?? Meta(document, "property", "article:author")
            ?? main.QuerySelector("[rel=author], [itemprop=author]")?.TextContent);
        var published = Meta(document, "property", "article:published_time")
            ?? main.QuerySelector("time[datetime]")?.GetAttribute("datetime");
        var date = DateTimeOffset.TryParse(published, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) ? parsed : (DateTimeOffset?)null;

        var text = ReadBlocks(main);
        if (text is null || !HasClosingTag(html, main))
        {
            return Fallback(hasExcerpt, "The article text appears incomplete or exceeds the storage limit.");
        }
        var tail = text.AsSpan(Math.Max(0, text.Length - 300)).ToString().ToLowerInvariant();
        if (ContainsAny(tail, "sign in to read", "log in to read", "subscribe to read", "subscribe to continue",
            "already a subscriber"))
        {
            return SignIn();
        }
        if (ContainsAny(tail, "continue reading", "read the full article", "read more to continue")
            || tail.EndsWith("...") || tail.EndsWith('\u2026')
            || main.QuerySelector("a[rel~=next]") is not null || document.Head?.QuerySelector("link[rel~=next]") is not null)
        {
            return Fallback(hasExcerpt, "The article text appears incomplete or exceeds the storage limit.");
        }
        if (text.Length < 120 || Clean(excerpt).StartsWith(Clean(text), StringComparison.OrdinalIgnoreCase))
        {
            return Fallback(hasExcerpt, "No complete readable article beyond the feed excerpt was found.");
        }

        return new(ArticleAvailability.FullArticle, "Readable main article retrieved.",
            new ReadableArticle(Limit(title), text, author.Length == 0 ? null : Limit(author), date));
    }

    private static string? ReadBlocks(IElement root)
    {
        var text = new StringBuilder();
        var elements = new Stack<IElement>();
        PushChildren(root);
        while (elements.TryPop(out var element))
        {
            if (element.LocalName is "p" or "h2" or "h3" or "li" or "blockquote" or "pre")
            {
                var block = Clean(element.TextContent);
                if (block.Length == 0)
                {
                    continue;
                }
                if (text.Length != 0)
                {
                    text.Append("\n\n");
                }
                if (text.Length + block.Length > MaxTextLength)
                {
                    return null;
                }
                text.Append(block);
            }
            else
            {
                PushChildren(element);
            }
        }
        return text.ToString();

        void PushChildren(IElement parent)
        {
            for (var child = parent.LastElementChild; child is not null; child = child.PreviousElementSibling)
            {
                elements.Push(child);
            }
        }
    }

    private static bool HasClosingTag(string html, IElement element)
    {
        var remaining = html.AsSpan(element.SourceReference?.Position.Index ?? 0);
        var tag = $"</{element.LocalName}";
        while (remaining.IndexOf(tag, StringComparison.OrdinalIgnoreCase) is var index and >= 0)
        {
            remaining = remaining[(index + tag.Length)..];
            if (remaining.TrimStart().StartsWith(">"))
            {
                return true;
            }
        }
        return false;
    }

    private static string Decode(byte[] body, string? charset)
    {
        // A BOM overrides the HTTP charset; otherwise use the declared encoding, or UTF-8.
        var encoding = Encoding.UTF8;
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                encoding = Encoding.GetEncoding(charset.Trim('"'));
            }
            catch (ArgumentException)
            {
                throw new FeedInputException("The article declares an unsupported text encoding.");
            }
        }
        using var reader = new StreamReader(new MemoryStream(body), encoding);
        return reader.ReadToEnd();
    }

    private static string? Meta(IDocument document, string attribute, string value) =>
        document.QuerySelector($"meta[{attribute}='{value}' i]")?.GetAttribute("content");

    private static string Clean(string? value) =>
        string.Join(' ', (value ?? "").Replace('\0', ' ').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Limit(string value) => value.Length <= 256 ? value
        : value[..(char.IsHighSurrogate(value[255]) ? 255 : 256)];

    private static bool ContainsAny(string text, params string[] markers) =>
        markers.Any(marker => text.Contains(marker, StringComparison.Ordinal));

    private static SourceArticle SignIn() =>
        new(ArticleAvailability.SignInRequired, "The publisher requires sign-in or a subscription.", null);

    private static SourceArticle Fallback(bool excerpt, string reason) =>
        new(excerpt ? ArticleAvailability.FeedExcerptOnly : ArticleAvailability.Unavailable, reason, null);
}
