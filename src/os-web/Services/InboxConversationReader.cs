using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using static TayOs.Mail.ConversationContent;

namespace TayOs.Services;

internal static class InboxConversationReader
{
    /// <summary>The triage failure for a conversation that couldn't be read or summarized in full.</summary>
    internal static JobFailedException IncompleteThread() => new("incomplete_thread",
        "A conversation could not be read in full. Its last good summary was kept.");
}

internal sealed class MailHtmlToText : IHtmlToText
{
    internal static MailHtmlToText Instance { get; } = new();

    public string Convert(string html)
    {
        CheckedText(html);
        // A standalone parser has no document/resource loader. Only text is read; URLs and embedded resources are never fetched.
        using var document = new HtmlParser(new HtmlParserOptions { IsScripting = false }).ParseDocument(html);
        foreach (var node in document.QuerySelectorAll("script, style, template, noscript, iframe, object, svg, [hidden]")) node.Remove();
        foreach (var node in document.QuerySelectorAll("br, p, div, li, tr, blockquote"))
            node.After(document.CreateTextNode("\n"));
        return CheckedText(document.Body?.TextContent ?? "");
    }
}
