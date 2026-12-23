using System.Globalization;
using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html;
using AngleSharp.Html.Parser;
using AngleSharp.Text;

namespace TayOs.News;

internal interface IArticleReader
{
    Task<SourceArticle> ReadAsync(string? url, string? excerpt, CancellationToken ct);
    Task<SourceArticle> ReadAsync(string? url, string? excerpt, NewsRequestCredential credential, CancellationToken ct);
}

internal sealed class ArticleReader(PublicHttpFetcher fetcher) : IArticleReader
{
    internal const int MaxTextLength = 32_768;
    private const string Noise =
        "script,style,noscript,template,svg,iframe,nav,aside,footer,form,dialog,[role=dialog],[aria-modal=true]";
    private const string Hidden = "[hidden],[aria-hidden=true i],[inert],dialog:not([open]),template,[style]";

    public Task<SourceArticle> ReadAsync(string? url, string? excerpt, CancellationToken ct) =>
        ReadCoreAsync(url, excerpt, null, ct);

    public async Task<SourceArticle> ReadAsync(string? url, string? excerpt, NewsRequestCredential credential, CancellationToken ct) =>
        (await ReadCoreAsync(url, excerpt, credential, ct)) with { CredentialOrigin = credential.Origin };

    private async Task<SourceArticle> ReadCoreAsync(string? url, string? excerpt, NewsRequestCredential? credential, CancellationToken ct)
    {
        var hasExcerpt = !string.IsNullOrWhiteSpace(excerpt);
        if (url is null)
        {
            return Fallback(hasExcerpt, "The feed did not provide a usable article link.");
        }

        try
        {
            var response = await fetcher.FetchAsync(PublicHttpFetcher.ParseUrl(url), ct, credential: credential);
            return await ExtractAsync(response, excerpt, hasExcerpt, credential, ct);
        }
        catch (FeedInputException ex) when (ex.Status is 401 or 402 or 403)
        {
            return SignIn(hasExcerpt);
        }
        catch (FeedInputException ex)
        {
            return Fallback(hasExcerpt, ex.Message.Replace("The feed", "The article", StringComparison.Ordinal))
                with { Retryable = ex.IsTransient };
        }
    }

    private static async Task<SourceArticle> ExtractAsync(FeedResponse response, string? excerpt, bool hasExcerpt,
        NewsRequestCredential? credential, CancellationToken ct)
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
        foreach (var element in document.QuerySelectorAll(Hidden).Where(HidesContent).ToArray())
        {
            element.Remove();
        }
        var heading = document.QuerySelectorAll("h1").FirstOrDefault(element =>
            !element.Ancestors().OfType<IElement>().Any(parent => parent.Matches("form,dialog,[role=dialog],[aria-modal=true],nav,aside")));
        var headings = $"{document.Title} {heading?.TextContent}".ToLowerInvariant();
        if (IsLoginUrl(response.FinalUrl)
            || IsBlockingLoginPrompt(Clean(document.Title).ToLowerInvariant())
            || IsBlockingLoginPrompt(Clean(heading?.TextContent).ToLowerInvariant())
            || (!response.Authenticated && (ContainsAny(headings, "subscriber-only")
                || document.QuerySelector("[itemprop=isAccessibleForFree][content=false]") is not null))
            || document.QuerySelector("[data-paywall=true]") is not null)
        {
            return SignIn(hasExcerpt);
        }

        var gates = document.QuerySelectorAll(
            "dialog,[role=dialog],[aria-modal=true],#challenge-form,#cf-challenge-running,[data-testid=paywall]");
        if (gates.Any(element => IsBlockingLoginPrompt(Clean(element.TextContent).ToLowerInvariant())))
        {
            return SignIn(hasExcerpt);
        }
        var loginPage = document.QuerySelector("input[type=password i]") is not null
            && (IsLoginHeading(document.Title) || IsLoginHeading(heading?.TextContent));
        if (loginPage)
        {
            return SignIn(hasExcerpt);
        }
        var gate = string.Join(' ', gates.Select(element => element.TextContent)).ToLowerInvariant();
        if (ContainsAny($"{headings} {gate}", "accept cookies", "cookie consent", "before you continue", "just a moment",
                "verify you are human", "checking your browser", "access denied", "enable javascript")
            || document.QuerySelector("meta[http-equiv=refresh i]") is not null
            || gates.Any(element => element.Matches("#challenge-form,#cf-challenge-running")))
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
        credential?.CheckParsedText(title);
        credential?.CheckParsedText(author);
        if (published is not null)
        {
            credential?.CheckParsedText(published);
        }
        var date = DateTimeOffset.TryParse(published, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) ? parsed : (DateTimeOffset?)null;

        var text = ReadBlocks(main, ct);
        if (text is null || !HasClosingTag(html, main, ct))
        {
            return Fallback(hasExcerpt, "The article text appears incomplete or exceeds the storage limit.");
        }
        credential?.CheckParsedText(text);
        var tail = text.AsSpan(Math.Max(0, text.Length - 300)).ToString().ToLowerInvariant();
        if (IsBlockingLoginPrompt(tail))
        {
            return SignIn(hasExcerpt);
        }
        if (ContainsAny(tail, "continue reading", "read the full article", "read more to continue")
            || tail.EndsWith("...") || tail.EndsWith('\u2026')
            || main.QuerySelector("a[rel~=next]") is not null || document.Head?.QuerySelector("link[rel~=next]") is not null)
        {
            return Fallback(hasExcerpt, "The article text appears incomplete or exceeds the storage limit.");
        }
        if (text.Length < 120 || Clean(excerpt).StartsWith(Clean(text), StringComparison.OrdinalIgnoreCase))
        {
            if (loginPage)
            {
                return SignIn(hasExcerpt);
            }
            return Fallback(hasExcerpt, "No complete readable article beyond the feed excerpt was found.");
        }

        return new(ArticleAvailability.FullArticle, "Readable main article retrieved.",
            new ReadableArticle(Limit(title), text, author.Length == 0 ? null : Limit(author), date));
    }

    private static bool HidesContent(IElement element) =>
        element.Matches("[hidden],[aria-hidden=true i],[inert],dialog:not([open]),template")
        || (element.GetAttribute("style") ?? "").Split(';').Any(declaration =>
        {
            var property = declaration.Split(':', 2, StringSplitOptions.TrimEntries);
            return property.Length == 2 && (property[0].ToLowerInvariant(), property[1].Split('!')[0].Trim().ToLowerInvariant())
                is ("display", "none") or ("visibility", "hidden" or "collapse");
        });

    private static bool IsLoginHeading(string? text) =>
        Clean(text).ToLowerInvariant() is "log in" or "login" or "sign in" or "signin";

    private static bool IsBlockingLoginPrompt(string text) => ContainsAny(text,
        "sign in to continue", "log in to continue", "subscribe to continue", "login required", "sign in required",
        "sign in to read this article", "log in to read this article", "subscribe to read this article",
        "sign in to read the full article", "log in to read the full article", "subscribe to read the full article")
        || text.Trim() is "sign in to read" or "log in to read" or "subscribe to read";

    private static string? ReadBlocks(IElement root, CancellationToken ct)
    {
        var text = new StringBuilder();
        var blockStart = 0;
        var hasProse = false;
        var pendingSpace = false;
        var blockTooLong = false;
        var nodes = new Stack<(INode? Node, bool InLink)>();
        nodes.Push((root, false));
        while (nodes.TryPop(out var item))
        {
            ct.ThrowIfCancellationRequested();
            var (node, inLink) = item;
            if (node is IText part)
            {
                var data = part.Data;
                hasProse |= !inLink && !string.IsNullOrWhiteSpace(data);
                AppendPart(data);
            }
            else if (node is IElement element && element.LocalName != "h1")
            {
                if (element.LocalName is "article" or "main" or "div" or "section" or "p" or "h2" or "h3"
                    or "h4" or "h5" or "h6" or "li" or "blockquote" or "pre" or "br" or "figcaption")
                {
                    if (!Flush())
                    {
                        return null;
                    }
                    nodes.Push((null, false));
                }
                for (var child = element.LastChild; child is not null; child = child.PreviousSibling)
                {
                    nodes.Push((child, inLink || element.LocalName == "a"));
                }
            }
            else if (node is null && !Flush())
            {
                return null;
            }
        }
        return Flush() ? text.ToString() : null;

        void AppendPart(string data)
        {
            if (blockTooLong)
            {
                return;
            }
            foreach (var ch in data)
            {
                var startsBlock = text.Length == blockStart;
                if (ch == '\0' || char.IsWhiteSpace(ch))
                {
                    pendingSpace = !startsBlock;
                    continue;
                }

                var separatorLength = startsBlock ? (blockStart == 0 ? 0 : 2) : (pendingSpace ? 1 : 0);
                if (text.Length + separatorLength + 1 > MaxTextLength)
                {
                    blockTooLong = true;
                    return;
                }
                if (separatorLength == 2)
                {
                    text.Append("\n\n");
                }
                else if (separatorLength == 1)
                {
                    text.Append(' ');
                }
                text.Append(ch);
                pendingSpace = false;
            }
        }

        bool Flush()
        {
            // Roll back link-only blocks, even if they would have exceeded the limit.
            if (!hasProse)
            {
                text.Length = blockStart;
            }
            else if (blockTooLong)
            {
                return false;
            }
            blockStart = text.Length;
            hasProse = false;
            pendingSpace = false;
            blockTooLong = false;
            return true;
        }
    }

    private static bool HasClosingTag(string html, IElement element, CancellationToken ct)
    {
        if (element.SourceReference?.Position.Index is not int start || start < 0 || start >= html.Length)
        {
            return false;
        }

        using var source = new TextSource(html[start..]);
        var tokenizer = new HtmlTokenizer(source, HtmlEntityProvider.ResolverExtended);
        if (!tokenizer.Get().IsStartTag(element.LocalName))
        {
            return false;
        }

        // Count only actual tags after this opening tag; comments, raw text and inert templates cannot close it.
        var depth = 1;
        var templateDepth = 0;
        while (tokenizer.Get() is { Type: not HtmlTokenType.EndOfFile } token)
        {
            ct.ThrowIfCancellationRequested();
            if (token.Type == HtmlTokenType.StartTag)
            {
                if (token.Name == "template")
                {
                    templateDepth++;
                }
                else if (templateDepth == 0 && token.Name == element.LocalName)
                {
                    depth++;
                }
                tokenizer.State = token.Name switch
                {
                    "script" => HtmlParseMode.Script,
                    "style" or "iframe" or "xmp" or "noembed" or "noframes" => HtmlParseMode.Rawtext,
                    "textarea" or "title" => HtmlParseMode.RCData,
                    "plaintext" => HtmlParseMode.Plaintext,
                    _ => HtmlParseMode.PCData
                };
            }
            else if (token.Type == HtmlTokenType.EndTag)
            {
                if (token.Name == "template" && templateDepth > 0)
                {
                    templateDepth--;
                }
                else if (templateDepth == 0 && token.Name == element.LocalName && --depth == 0)
                {
                    return true;
                }
            }
        }
        return false;
    }

    internal static async Task<bool> IsFeedLoginAsync(FeedResponse response, CancellationToken ct)
    {
        if (IsLoginUrl(response.FinalUrl))
        {
            return true;
        }
        var html = Decode(response.Body, response.Charset);
        if (response.MediaType is not ("text/html" or "application/xhtml+xml")
            && !html.TrimStart().StartsWith("<html", StringComparison.OrdinalIgnoreCase)
            && !html.TrimStart().StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        using var document = await new HtmlParser().ParseDocumentAsync(html, ct);
        return document.QuerySelector("input[type=password i]") is not null || IsLoginHeading(document.Title)
            || IsBlockingLoginPrompt(Clean(document.Title).ToLowerInvariant());
    }

    private static bool IsLoginUrl(Uri url) => url.Segments.Any(segment => segment.Trim('/').ToLowerInvariant() is
        "login" or "log-in" or "signin" or "sign-in" or "authenticate" or "oauth" or "sso");

    internal static string Decode(byte[] body, string? charset)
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

    // Taylor OS doesn't sign in to publishers, so a gated article uses the feed excerpt.
    private static SourceArticle SignIn(bool excerpt) =>
        Fallback(excerpt, "The publisher requires sign-in or a subscription.") with { AccessDenied = true };

    private static SourceArticle Fallback(bool excerpt, string reason) =>
        new(excerpt ? ArticleAvailability.FeedExcerptOnly : ArticleAvailability.Unavailable, reason, null);
}
