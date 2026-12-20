using System.Net;
using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Google.Apis.Gmail.v1;
using Google.Apis.Gmail.v1.Data;
using Google.Apis.Requests;
using Microsoft.AspNetCore.WebUtilities;
using GraphMessage = Microsoft.Graph.Models.Message;

namespace TayOs.Services;

/// <summary>
/// Reads whole conversations for Inbox triage with read-only requests. Each provider's <see cref="IConversationFeature"/>
/// binds its read; <paramref name="token"/> is called before each request and returns the access token to send.
/// </summary>
internal delegate Task<List<ConversationMessage>> ConversationRead(HttpClient client, string? conversationId, string anchor,
    Func<CancellationToken, Task<string>> token, CancellationToken ct);

internal static class InboxConversationReader
{
    internal const int MaxConversationChars = 512_000;
    private const int MaxGraphPages = 200;
    private static readonly string[] GraphFields = ["id", "conversationId", "sentDateTime", "receivedDateTime", "from", "subject", "body"];

    /// <summary>Reads <paramref name="thread"/> with <paramref name="read"/> and checks that every target came back once.</summary>
    public static async Task<IReadOnlyList<ConversationMessage>> ReadAsync(ConversationRead read, HttpClient client,
        TriageThread thread, Func<CancellationToken, Task<string>> token, CancellationToken ct)
    {
        var messages = await read(client, thread.ConversationId, thread.Targets.First().Id, token, ct);
        var ids = messages.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        if (ids.Count != messages.Count || !thread.Targets.All(t => ids.Contains(t.Id))) throw Incomplete();
        return messages.OrderBy(m => m.Sent).ThenBy(m => m.Id, StringComparer.Ordinal).ToArray();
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
            Microsoft.Graph.Models.BodyType.Html => HtmlText(text),
            Microsoft.Graph.Models.BodyType.Text => CheckedText(text),
            _ => throw Incomplete()
        };
        return new(id, sent, message.From?.EmailAddress?.Address ?? "", message.Subject ?? "", body);
    }

    public static async Task<List<ConversationMessage>> GmailAsync(HttpClient client, string? conversationId, string anchor,
        Func<CancellationToken, Task<string>> authorize, CancellationToken ct)
    {
        if (conversationId is null)
        {
            var get = GoogleSdkSession.Gmail.Users.Messages.Get("me", anchor);
            get.Format = UsersResource.MessagesResource.GetRequest.FormatEnum.Full;
            var message = await GmailGetAsync(client, get, authorize, ct);
            if (message.Id != anchor) throw Incomplete();
            if (string.IsNullOrEmpty(message.ThreadId)) return [await FromGmailAsync(message, client, authorize, ct)];
            conversationId = message.ThreadId;
        }

        // Unlike Graph, Gmail's Threads.get returns the complete thread in one response; no folder/label filter or page token.
        var threadRequest = GoogleSdkSession.Gmail.Users.Threads.Get("me", conversationId);
        threadRequest.Format = UsersResource.ThreadsResource.GetRequest.FormatEnum.Full;
        var thread = await GmailGetAsync(client, threadRequest, authorize, ct);
        if (thread.Id != conversationId || thread.Messages is not { Count: > 0 } parts) throw Incomplete();
        var messages = new List<ConversationMessage>();
        var budget = 0;
        foreach (var message in parts)
        {
            if (message is null || message.ThreadId != conversationId) throw Incomplete();
            Add(messages, await FromGmailAsync(message, client, authorize, ct), ref budget);
        }
        return messages;
    }

    private static async Task<T> GmailGetAsync<T>(HttpClient client, IClientServiceRequest<T> request,
        Func<CancellationToken, Task<string>> authorize, CancellationToken ct) where T : class
    {
        var (status, result, error) = await GoogleSdkSession.GetAsync(client, request, await authorize(ct), ct);
        if (result is not null) return result;
        throw status switch
        {
            HttpStatusCode.Forbidden when error.Contains("rateLimitExceeded", StringComparison.OrdinalIgnoreCase)
                => new AccountProviderException(AccountProviderFailure.Throttled),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new AccountProviderException(AccountProviderFailure.ReconnectRequired),
            HttpStatusCode.NotFound => Incomplete(),
            _ => new AccountProviderException(AccountProviderFailure.Transient)
        };
    }

    private static async Task<ConversationMessage> FromGmailAsync(Message message, HttpClient client,
        Func<CancellationToken, Task<string>> authorize, CancellationToken ct)
    {
        if (message.Id is not { Length: > 0 } id || message.Payload is not { } payload
            || message.InternalDate is not long ms || ms < 0 || ms > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
            throw Incomplete();
        var text = await MimeTextAsync(payload, 0, id, client, authorize, ct);
        return new(id, DateTimeOffset.FromUnixTimeMilliseconds(ms), Header(payload, "From") ?? "", Header(payload, "Subject") ?? "", text ?? "");
    }

    private static async Task<string?> MimeTextAsync(MessagePart part, int depth, string messageId, HttpClient client,
        Func<CancellationToken, Task<string>> authorize, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (depth >= 32 || part.MimeType is not { Length: > 0 } mediaType) throw Incomplete();
        if (!string.IsNullOrEmpty(part.Filename)
            || Header(part, "Content-Disposition")?.Split(';', 2)[0].Trim().Equals("attachment", StringComparison.OrdinalIgnoreCase) == true)
            return null;
        mediaType = mediaType.ToLowerInvariant();
        if (mediaType.StartsWith("multipart/", StringComparison.Ordinal))
        {
            if (part.Parts is not { Count: > 0 } parts) throw Incomplete();
            if (mediaType == "multipart/alternative")
            {
                // Prefer plain text over the HTML representation of the same content.
                foreach (var child in parts.OrderBy(p => p?.MimeType == "text/plain" ? 0 : 1))
                    if (await MimeTextAsync(child ?? throw Incomplete(), depth + 1, messageId, client, authorize, ct)
                        is { Length: > 0 } alternative) return alternative;
                return null;
            }
            var text = new StringBuilder();
            foreach (var child in parts)
            {
                if (await MimeTextAsync(child ?? throw Incomplete(), depth + 1, messageId, client, authorize, ct)
                    is { Length: > 0 } value)
                {
                    if (text.Length + value.Length + 1 > MaxConversationChars) throw Incomplete();
                    text.AppendLine(value);
                }
            }
            return text.ToString();
        }
        if (mediaType is not ("text/html" or "text/plain")) return null;
        if (part.Body is not { } body || body.Size > MaxConversationChars * 4) throw Incomplete();
        if (body is { Data: null, AttachmentId: { Length: > 0 } bodyId })
        {
            // Gmail may put an ordinary text body behind this endpoint. Named files and MIME attachments were excluded above.
            var request = GoogleSdkSession.Gmail.Users.Messages.Attachments.Get("me", messageId, bodyId);
            body = await GmailGetAsync(client, request, authorize, ct);
            if (body.Size != part.Body.Size) throw Incomplete();
        }
        if (body.Data is not { } data) return body.Size == 0 ? "" : throw Incomplete();
        if (data.Length > MaxConversationChars * 6) throw Incomplete();
        try
        {
            var contentType = Header(part, "Content-Type");
            var charset = System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType, out var type)
                ? type.CharSet?.Trim('"') : null;
            var encoding = charset is null ? new UTF8Encoding(false, true)
                : Encoding.GetEncoding(charset, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            var bytes = WebEncoders.Base64UrlDecode(data);
            if (body.Size is > 0 && bytes.Length != body.Size) throw Incomplete();
            var text = encoding.GetString(bytes);
            return mediaType == "text/html" ? HtmlText(text) : CheckedText(text);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or NotSupportedException)
        {
            throw Incomplete();
        }
    }

    private static string? Header(MessagePart part, string name) =>
        part.Headers?.FirstOrDefault(h => string.Equals(h?.Name, name, StringComparison.OrdinalIgnoreCase))?.Value;

    private static string HtmlText(string html)
    {
        CheckedText(html);
        // A standalone parser has no document/resource loader. Only text is read; URLs and embedded resources are never fetched.
        using var document = new HtmlParser(new HtmlParserOptions { IsScripting = false }).ParseDocument(html);
        foreach (var node in document.QuerySelectorAll("script, style, template, noscript, iframe, object, svg, [hidden]")) node.Remove();
        foreach (var node in document.QuerySelectorAll("br, p, div, li, tr, blockquote"))
            node.After(document.CreateTextNode("\n"));
        return CheckedText(document.Body?.TextContent ?? "");
    }

    private static string CheckedText(string text) => text.Length <= MaxConversationChars ? text : throw Incomplete();

    private static void Add(List<ConversationMessage> messages, ConversationMessage message, ref int budget)
    {
        budget += message.Body.Length + message.From.Length + message.Subject.Length + 32;
        if (budget > MaxConversationChars) throw Incomplete();
        messages.Add(message);
    }

    private static AccountProviderException Incomplete() => new(AccountProviderFailure.Incomplete);

    /// <summary>The triage failure for a conversation that couldn't be read or summarized in full.</summary>
    internal static JobFailedException IncompleteThread() => new("incomplete_thread",
        "A conversation could not be read in full. Its last good summary was kept.");
}
