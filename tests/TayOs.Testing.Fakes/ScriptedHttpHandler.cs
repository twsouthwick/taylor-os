using System.Collections.Concurrent;
using System.Net.Http.Headers;

namespace TayOs.Testing.Fakes;

/// <summary>Captures request snapshots and serves responses without making network calls.</summary>
public sealed class ScriptedHttpHandler : HttpMessageHandler
{
    private readonly ConcurrentQueue<HttpResponseMessage> _responses = new();
    private readonly ConcurrentQueue<CapturedRequest> _requests = new();
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? _respond;

    public ScriptedHttpHandler(params HttpResponseMessage[] responses) => _responses = new(responses);

    public ScriptedHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : this((request, _) => Task.FromResult(respond(request))) { }

    public ScriptedHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) =>
        _respond = respond;

    public sealed record CapturedRequest(HttpMethod Method, Uri? RequestUri, HttpRequestHeaders Headers,
        IReadOnlyDictionary<string, string[]> ContentHeaders, byte[]? Body);

    public IReadOnlyList<CapturedRequest> Requests => _requests.ToArray();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var content = request.Content;
        var body = content is null ? null : await content.ReadAsByteArrayAsync(cancellationToken);
        using var headerSnapshot = new HttpRequestMessage();
        foreach (var header in request.Headers)
            headerSnapshot.Headers.TryAddWithoutValidation(header.Key, header.Value);
        _requests.Enqueue(new(request.Method, request.RequestUri, headerSnapshot.Headers, CopyHeaders(content?.Headers), body));

        if (_respond is not null)
            return await _respond(request, cancellationToken);
        return _responses.TryDequeue(out var response)
            ? response
            : throw new InvalidOperationException($"No scripted response remains for {request.Method} {request.RequestUri}.");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            while (_responses.TryDequeue(out var response))
                response.Dispose();
        base.Dispose(disposing);
    }

    private static Dictionary<string, string[]> CopyHeaders(IEnumerable<KeyValuePair<string, IEnumerable<string>>>? headers) =>
        (headers ?? []).ToDictionary(header => header.Key, header => header.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
}
