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
        // Arrange
        using var endpoint = FakeEmbeddingEndpoint.Returning("""
            {"data":[{"index":1,"embedding":[0,1]},{"index":0,"embedding":[1,0]}],"usage":{"total_tokens":4}}
            """);
        using var generator = new EndpointEmbeddingGenerator(new HttpClient(endpoint), Settings);

        // Act
        var result = await generator.GenerateAsync(["first", "second"]);

        // Assert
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
        // Arrange
        using var endpoint = FakeEmbeddingEndpoint.Returning("""{"data":[{"index":0,"embedding":[1,0,0]}]}""");
        using var generator = new EndpointEmbeddingGenerator(new HttpClient(endpoint), Settings with { Dimensions = 2 });

        // Act
        var failure = await Record.ExceptionAsync(() => generator.GenerateAsync(["first"]));

        // Assert
        Assert.IsType<InvalidOperationException>(failure);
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
        // Arrange
        using var endpoint = FakeEmbeddingEndpoint.Returning(reply);
        using var generator = new EndpointEmbeddingGenerator(new HttpClient(endpoint), Settings);

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(() => generator.GenerateAsync(Enumerable.Repeat("input", inputCount)));
    }

    [Fact]
    public async Task AnUnsuccessfulResponseCarriesItsStatusForTheRetryDecision()
    {
        // Arrange
        using var endpoint = new FakeEmbeddingEndpoint(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)));
        using var generator = new EndpointEmbeddingGenerator(new HttpClient(endpoint), Settings);

        // Act
        var failure = await Record.ExceptionAsync(() => generator.GenerateAsync(["first"]));

        // Assert
        Assert.Equal(HttpStatusCode.TooManyRequests, Assert.IsType<HttpRequestException>(failure).StatusCode);
    }
}
