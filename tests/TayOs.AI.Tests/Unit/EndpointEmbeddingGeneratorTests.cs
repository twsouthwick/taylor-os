using System.Net;
using System.Text.Json;
using TayOs.Services;
using TayOs.Ai;
using TayOs.Tests.Fakes;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class EndpointEmbeddingGeneratorTests
{
    private static readonly EmbeddingSettings Settings = new("https://embeddings.example.test/v1/embeddings", "synthetic-v1", "synthetic-key", null);

    [Fact]
    public async Task SendsOnlyTheModelAndInputAndReturnsVectorsInInputOrder()
    {
        using var endpoint = FakeEmbeddingEndpoint.Returning("""
            {"data":[{"index":1,"embedding":[0,1]},{"index":0,"embedding":[1,0]}],"usage":{"total_tokens":4}}
            """);
        using var generator = new EndpointEmbeddingGenerator(new HttpClient(endpoint), Settings);

        var result = await generator.GenerateAsync(["first", "second"]);

        Assert.Equal([[1f, 0f], [0f, 1f]], result.Select(e => e.Vector.ToArray()));
        var (request, body) = Assert.Single(endpoint.Requests);
        Assert.Equal((HttpMethod.Post, Settings.Endpoint), (request.Method, request.RequestUri!.AbsoluteUri));
        Assert.Equal(("Bearer", "synthetic-key"), (request.Headers.Authorization!.Scheme, request.Headers.Authorization.Parameter));
        using var json = JsonDocument.Parse(body);
        Assert.Equal(["input", "model"], json.RootElement.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(["first", "second"], json.RootElement.GetProperty("input").EnumerateArray().Select(v => v.GetString()));
    }

    [Fact]
    public async Task ConfiguredDimensionsAreRequestedAndEnforced()
    {
        using var endpoint = FakeEmbeddingEndpoint.Returning("""{"data":[{"index":0,"embedding":[1,0,0]}]}""");
        using var generator = new EndpointEmbeddingGenerator(new HttpClient(endpoint), Settings with { Dimensions = 2 });

        await Assert.ThrowsAsync<InvalidOperationException>(() => generator.GenerateAsync(["first"]));

        using var json = JsonDocument.Parse(Assert.Single(endpoint.Requests).Body);
        Assert.Equal(2, json.RootElement.GetProperty("dimensions").GetInt32());
    }

    [Theory]
    [InlineData("""{"data":[]}""", 1)]
    [InlineData("""{"data":[{"index":0,"embedding":[1]},{"index":1,"embedding":[1]}]}""", 1)]
    [InlineData("""{"data":[{"index":1,"embedding":[1]}]}""", 1)]
    [InlineData("""{"data":[{"index":0,"embedding":[1]},{"index":0,"embedding":[1]}]}""", 2)]
    [InlineData("""{"data":[{"index":0,"embedding":[]}]}""", 1)]
    [InlineData("""{"data":[{"index":0,"embedding":[1e40]}]}""", 1)]
    public async Task UnexpectedVectorsAreRejected(string reply, int inputCount)
    {
        using var endpoint = FakeEmbeddingEndpoint.Returning(reply);
        using var generator = new EndpointEmbeddingGenerator(new HttpClient(endpoint), Settings);

        await Assert.ThrowsAsync<InvalidOperationException>(() => generator.GenerateAsync(Enumerable.Repeat("input", inputCount)));
    }

    [Fact]
    public async Task AnUnsuccessfulResponseCarriesItsStatusForTheRetryDecision()
    {
        using var endpoint = new FakeEmbeddingEndpoint(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)));
        using var generator = new EndpointEmbeddingGenerator(new HttpClient(endpoint), Settings);

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => generator.GenerateAsync(["first"]));

        Assert.Equal(HttpStatusCode.TooManyRequests, failure.StatusCode);
    }
}
