using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using static TayOs.Mail.ConversationContent;

namespace TayOs.Mail;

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

internal static class MailHtmlToTextExtensions
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>Registers the HTML-to-text conversion that the mail features of connected accounts use for message bodies.</summary>
        internal ITayOsBuilder AddMailHtmlToText()
        {
            builder.Builder.Services.TryAddSingleton<IHtmlToText>(MailHtmlToText.Instance);
            return builder;
        }
    }
}
