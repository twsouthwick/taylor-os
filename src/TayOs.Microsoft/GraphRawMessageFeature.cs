using System.Net;

namespace TayOs.Providers.Microsoft;

/// <summary>Reads a message's MIME content with <c>GET /me/messages/{id}/$value</c>, streamed up to a byte cap.</summary>
internal sealed class GraphRawMessageFeature(IAccountFeatureContext context) : IRawMessageFeature
{
    public async Task<RawMessage> ReadAsync(string messageId, int maxBytes, ProviderRequestCheck authorize, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(messageId);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        try
        {
            return await ReadOnceAsync();
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired && context.Tokens.CanRetryRejected)
        {
            await authorize(ct);
            await context.Tokens.RefreshAsync(ct);
            return await ReadOnceAsync();
        }

        async Task<RawMessage> ReadOnceAsync()
        {
            await authorize(ct);
            var access = await context.Tokens.GetAsync(ct);
            await authorize(ct);
            var graph = new GraphSdkSession(context.Http, access);
            // Inbox sync stores immutable IDs, so the read must address the message the same way.
            var request = graph.Client.Me.Messages[messageId].Content.ToGetRequestInformation(config =>
                config.Headers.Add("Prefer", "IdType=\"ImmutableId\""));
            try
            {
                return await SendAsync(graph, request);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException
                || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                // Connection failures, broken body streams and HttpClient timeouts are transient; caller cancellation is not.
                throw new AccountProviderException(AccountProviderFailure.Transient);
            }
        }

        async Task<RawMessage> SendAsync(GraphSdkSession graph, global::Microsoft.Kiota.Abstractions.RequestInformation request)
        {
            using var response = await graph.SendRawAsync(request, ct);
            switch (response.StatusCode)
            {
                case HttpStatusCode.OK:
                    return await BoundedContent.ReadAsync(response.Content, maxBytes, ct) is { } bytes
                        ? RawMessage.Read(bytes) : RawMessage.TooLarge;
                case HttpStatusCode.NotFound:
                    return RawMessage.NotFound;
                case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                    throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
                default:
                    ProviderResponses.ThrowIfUnavailable(response);
                    throw new AccountProviderException(AccountProviderFailure.Transient);
            }
        }
    }
}
