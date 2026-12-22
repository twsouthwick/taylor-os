using System.Net;

namespace TayOs.Tests.Fakes;

/// <summary>
/// An OpenAI-compatible embeddings endpoint. The first request runs <paramref name="firstResponse"/>; later requests
/// return one two-dimensional vector. It records requests and never reaches the network.
/// </summary>
internal sealed class FakeEmbeddingEndpoint(Func<CancellationToken, Task<HttpResponseMessage>> firstResponse) : HttpMessageHandler
{
    private int _attempts;
    public int Attempts => Volatile.Read(ref _attempts);
    public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add((request, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
        return Interlocked.Increment(ref _attempts) == 1
            ? await firstResponse(cancellationToken)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"index":0,"embedding":[1,0]}]}""") };
    }

    public static FakeEmbeddingEndpoint Returning(string json) =>
        new(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) }));
}
