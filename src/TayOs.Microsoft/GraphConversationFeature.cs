using Microsoft.Extensions.DependencyInjection;
using Microsoft.Graph.Models;
using GraphMessage = Microsoft.Graph.Models.Message;
using static TayOs.Mail.ConversationContent;

namespace TayOs.Providers.Microsoft;

internal sealed class GraphConversationFeature(IAccountFeatureContext context) : IConversationFeature, IMessageBodyFeature
{
    private const int MaxGraphPages = 200;
    private static readonly string[] GraphFields = ["id", "conversationId", "sentDateTime", "receivedDateTime", "from", "subject", "body"];

    public async Task<IReadOnlyList<ConversationMessage>> ReadAsync(TriageThread thread, ProviderRequestCheck authorize,
        CancellationToken ct)
    {
        try
        {
            return await ReadThreadAsync();
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired && context.Tokens.CanRetryRejected)
        {
            await authorize(ct);
            await context.Tokens.RefreshAsync(ct);
            return await ReadThreadAsync();
        }

        async Task<IReadOnlyList<ConversationMessage>> ReadThreadAsync()
        {
            try
            {
                return Complete(thread, await ReadMessagesAsync(thread.ConversationId, thread.Targets.First().Id, authorize, ct));
            }
            catch (GraphPayloadException)
            {
                throw new AccountProviderException(AccountProviderFailure.Transient);
            }
        }
    }

    public async Task<ConversationMessage> ReadBodyAsync(string messageId, ProviderRequestCheck authorize, CancellationToken ct)
    {
        try
        {
            return await ReadAsync();
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired && context.Tokens.CanRetryRejected)
        {
            await authorize(ct);
            await context.Tokens.RefreshAsync(ct);
            return await ReadAsync();
        }

        async Task<ConversationMessage> ReadAsync()
        {
            try
            {
                var graph = new GraphSdkSession(context.Http, await TokenAsync(authorize, ct));
                var (message, _) = await graph.SendAsync(sdk => sdk.Me.Messages[messageId].GetAsync(config =>
                {
                    config.QueryParameters.Select = GraphFields;
                    config.Headers.Add("Prefer", "IdType=\"ImmutableId\"");
                }, ct));
                return message.Id == messageId ? FromGraph(message) : throw Incomplete();
            }
            catch (GraphPayloadException)
            {
                throw new AccountProviderException(AccountProviderFailure.Transient);
            }
        }
    }

    private async Task<List<ConversationMessage>> ReadMessagesAsync(string? conversationId, string anchor,
        ProviderRequestCheck authorize, CancellationToken ct)
    {
        if (conversationId is null)
        {
            var graph = new GraphSdkSession(context.Http, await TokenAsync(authorize, ct));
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
            var graph = new GraphSdkSession(context.Http, await TokenAsync(authorize, ct));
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

    private async Task<string> TokenAsync(ProviderRequestCheck authorize, CancellationToken ct)
    {
        await authorize(ct);
        var access = await context.Tokens.GetAsync(ct);
        await authorize(ct);
        return access;
    }

    private ConversationMessage FromGraph(GraphMessage message)
    {
        if (message.Id is not { Length: > 0 } id || (message.SentDateTime ?? message.ReceivedDateTime) is not { } sent
            || message.Body is not { Content: { } text, ContentType: { } type }) throw Incomplete();
        var body = type switch
        {
            BodyType.Html => context.Services.GetRequiredService<IHtmlToText>().Convert(text),
            BodyType.Text => CheckedText(text),
            _ => throw Incomplete()
        };
        return new(id, sent, message.From?.EmailAddress?.Address ?? "", message.Subject ?? "", body);
    }
}
