using System.Net.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Services;
using TayOs.Ai;
using TayOs.Tests.Fakes;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class EmbeddingRegistrationTests
{
    private const string Key = "private-test-value";

    [Theory]
    [InlineData("EMBEDDINGS_ENDPOINT", "http://embeddings.example.test/v1", "must be HTTPS or loopback HTTP")]
    [InlineData("EMBEDDINGS_ENDPOINT", "https://user:secret@embeddings.example.test/v1", "without credentials")]
    [InlineData("EMBEDDINGS_ENDPOINT", "https://embeddings.example.test/v1?api-key=x", "without credentials or a query")]
    [InlineData("EMBEDDINGS_ENDPOINT", "https://embeddings.example.test/v1#fragment", "must be HTTPS")]
    [InlineData("EMBEDDINGS_ENDPOINT", "/v1/embeddings", "must be HTTPS")]
    [InlineData("EMBEDDINGS_DIMENSIONS", "0", "between 1 and 2000")]
    [InlineData("EMBEDDINGS_DIMENSIONS", "2001", "between 1 and 2000")]
    [InlineData("EMBEDDINGS_DIMENSIONS", "eight", "between 1 and 2000")]
    [InlineData("EMBEDDINGS_SIMILARITY_THRESHOLD", "0", "greater than 0 and at most 1")]
    [InlineData("EMBEDDINGS_SIMILARITY_THRESHOLD", "1.5", "greater than 0 and at most 1")]
    [InlineData("EMBEDDINGS_SIMILARITY_THRESHOLD", "NaN", "greater than 0 and at most 1")]
    public void InvalidSettingsDisableEmbeddingsWithADiagnosticThatOmitsTheKey(string name, string value, string reason)
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        var diagnostic = services.AddTayOsEmbeddings(Configuration((name, value)));

        // Assert
        Assert.Contains(reason, diagnostic);
        Assert.DoesNotContain(Key, diagnostic);
        Assert.Equal(typeof(IHostedService), Assert.Single(services).ServiceType);
    }

    [Fact]
    public void OverlongModelNamesAreRejected()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        var diagnostic = services.AddTayOsEmbeddings(Configuration(("EMBEDDINGS_MODEL", new string('m', 257))));

        // Assert
        Assert.Contains("EMBEDDINGS_MODEL exceeds 256 characters", diagnostic);
        Assert.Equal(typeof(IHostedService), Assert.Single(services).ServiceType);
    }

    [Fact]
    public void LoopbackHttpIsAllowedAndDimensionsAreOptional()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        var diagnostic = services.AddTayOsEmbeddings(Configuration(("EMBEDDINGS_ENDPOINT", "http://127.0.0.1:5005/v1/embeddings")));

        // Assert
        Assert.Null(diagnostic);
        using var provider = services.BuildServiceProvider();

        Assert.Equal(new EmbeddingSettings("http://127.0.0.1:5005/v1/embeddings", "synthetic", Key, null),
            provider.GetRequiredService<EmbeddingSettings>());
        Assert.DoesNotContain(Key, provider.GetRequiredService<EmbeddingSettings>().ToString());
        // The mail module reads the model and dimensions from the generator's metadata.
        var metadata = provider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>().GetService<EmbeddingGeneratorMetadata>();
        Assert.Equal(("synthetic", null), (metadata?.DefaultModelId, metadata?.DefaultModelDimensions));
    }

    [Theory]
    [InlineData(null, EmbeddingSettings.DefaultSimilarityThreshold)]
    [InlineData("0.9", 0.9)]
    public void TheCleanupSimilarityThresholdIsConfigurable(string? threshold, double expected)
    {
        // Arrange
        var services = new ServiceCollection();
        var configuration = threshold is null ? Configuration() : Configuration(("EMBEDDINGS_SIMILARITY_THRESHOLD", threshold));

        // Act
        var diagnostic = services.AddTayOsEmbeddings(configuration);

        // Assert
        Assert.Null(diagnostic);
        using var provider = services.BuildServiceProvider();
        Assert.Equal(expected, provider.GetRequiredService<EmbeddingSettings>().SimilarityThreshold);
    }

    [Fact]
    public void TheEndpointClientNeverFollowsRedirectsAndBoundsResponses()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        var diagnostic = services.AddTayOsEmbeddings(Configuration());

        // Assert
        Assert.Null(diagnostic);
        using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(EndpointEmbeddingGenerator));
        using var handler = provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(nameof(EndpointEmbeddingGenerator));

        Assert.Equal(TimeSpan.FromSeconds(30), client.Timeout);
        Assert.Equal(2 * 1024 * 1024, client.MaxResponseContentBufferSize);
        Assert.False(Assert.IsType<SocketsHttpHandler>(PrimaryHandler(handler)).AllowAutoRedirect);
    }

    [Fact]
    public void AnEarlierRegisteredGeneratorTakesPrecedence()
    {
        // Arrange
        var fake = new DeterministicEmbeddingGenerator();
        var services = new ServiceCollection()
            .AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(fake);

        // Act
        var diagnostic = services.AddTayOsEmbeddings(Configuration());

        // Assert
        Assert.Null(diagnostic);
        using var provider = services.BuildServiceProvider();
        Assert.Same(fake, provider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>());
    }

    private static IConfiguration Configuration(params (string Name, string Value)[] overrides)
    {
        var values = new Dictionary<string, string?>
        {
            ["EMBEDDINGS_ENDPOINT"] = "https://embeddings.example.test/v1/embeddings",
            ["EMBEDDINGS_MODEL"] = "synthetic",
            ["EMBEDDINGS_KEY"] = Key
        };
        foreach (var (name, value) in overrides)
        {
            values[name] = value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static HttpMessageHandler PrimaryHandler(HttpMessageHandler handler)
    {
        while (handler is DelegatingHandler delegating)
        {
            handler = delegating.InnerHandler!;
        }

        return handler;
    }
}
