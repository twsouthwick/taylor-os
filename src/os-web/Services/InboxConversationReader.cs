using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using GraphMessage = Microsoft.Graph.Models.Message;

using static TayOs.Mail.ConversationContent;

namespace TayOs.Services;

/// <summary>
/// Reads whole conversations for Inbox triage with read-only requests. Each provider's <see cref="IConversationFeature"/>
/// binds its read; <paramref name="token"/> is called before each request and returns the access token to send.
/// </summary>
internal delegate Task<List<ConversationMessage>> ConversationRead(HttpClient client, string? conversationId, string anchor,
    Func<CancellationToken, Task<string>> token, CancellationToken ct);

internal static class InboxConversationReader
{
    private const int MaxGraphPages = 200;
    private static readonly string[] GraphFields = ["id", "conversationId", "sentDateTime", "receivedDateTime", "from", "subject", "body"];

    /// <summary>Reads <paramref name="thread"/> with <paramref name="read"/> and checks that every target came back once.</summary>
    public static async Task<IReadOnlyList<ConversationMessage>> ReadAsync(ConversationRead read, HttpClient client,
        TriageThread thread, Func<CancellationToken, Task<string>> token, CancellationToken ct)
    {
        var messages = await read(client, thread.ConversationId, thread.Targets.First().Id, token, ct);
        return Complete(thread, messages);
    }

    public static async Task<List<ConversationMessage>> GraphAsync(HttpClient client, string? conversationId, string anchor,
        Func<CancellationToken, Task<string>> authorize, CancellationToken ct)
    {
        if (conversationId is null)
        {
            var graph = new GraphSdkSession(client, await authorize(ct));
            var (message, _) = await graph.SendAsync(sdk => sdk.Me.Messages[anchor].GetAsync(config =>
            {
                config.QueryParameters.Select = GraphFields;
                config.Headers.Add("Prefer", "IdType=\"ImmutableId\"");
            }, ct));
            if (message.Id != anchor) throw Incomplete();
            if (string.IsNullOrEmpty(message.ConversationId)) return [FromGraph(message)];
            conversationId = message.ConversationId;
        }

        var messages = new List<ConversationMessage>();
        var budget = 0;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        string? next = null;
        for (var i = 0; i < MaxGraphPages; i++)
        {
            var graph = new GraphSdkSession(client, await authorize(ct));
            var (page, _) = await graph.SendAsync(sdk => (next is null ? sdk.Me.Messages : sdk.Me.Messages.WithUrl(next)).GetAsync(config =>
            {
                config.Headers.Add("Prefer", "IdType=\"ImmutableId\"");
                if (next is null)
                {
                    config.QueryParameters.Filter = $"conversationId eq '{conversationId.Replace("'", "''", StringComparison.Ordinal)}'";
                    config.QueryParameters.Select = GraphFields;
                    config.QueryParameters.Top = 25;
                }
            }, ct));
            if (page.Value is null) throw Incomplete();
            foreach (var message in page.Value)
            {
                if (message is null || message.ConversationId != conversationId) throw Incomplete();
                Add(messages, FromGraph(message), ref budget);
            }
            if (page.OdataNextLink is not { } link) return messages;
            if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || !GraphSdkSession.IsGraphEndpoint(uri)
                || !uri.AbsolutePath.Equals("/v1.0/me/messages", StringComparison.OrdinalIgnoreCase) || !visited.Add(link))
                throw Incomplete();
            next = link;
        }
        throw Incomplete();
    }

    private static ConversationMessage FromGraph(GraphMessage message)
    {
        if (message.Id is not { Length: > 0 } id || (message.SentDateTime ?? message.ReceivedDateTime) is not { } sent
            || message.Body is not { Content: { } text, ContentType: { } type }) throw Incomplete();
        var body = type switch
        {
            Microsoft.Graph.Models.BodyType.Html => MailHtmlToText.Instance.Convert(text),
            Microsoft.Graph.Models.BodyType.Text => CheckedText(text),
            _ => throw Incomplete()
        };
        return new(id, sent, message.From?.EmailAddress?.Address ?? "", message.Subject ?? "", body);
    }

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
