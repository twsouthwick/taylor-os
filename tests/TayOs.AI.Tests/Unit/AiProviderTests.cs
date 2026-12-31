using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using TayOs.Models;
using TayOs.Services;
using TayOs.Ai;
using TayOs.Tests.Fakes;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class AiProviderTests
{
    private static readonly AgentRequest Request = new("classifier", "Classify synthetic mail.");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmbeddingConfigurationIsOptInAndDiagnosesMissingFieldsWithoutSecrets(bool partial)
    {
        // Arrange
        var values = partial ? new Dictionary<string, string?>
        {
            ["EMBEDDINGS_ENDPOINT"] = "https://example.test/embeddings",
            ["EMBEDDINGS_KEY"] = "private-test-value"
        } : [];
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        // Act
        var (services, diagnostic) = BuildValidatedServices(configuration);
        using var provider = services;

        // Assert
        if (partial)
        {
            Assert.Contains("EMBEDDINGS_MODEL", diagnostic);
            Assert.DoesNotContain("private-test-value", diagnostic);
        }
        else
        {
            Assert.Null(diagnostic);
        }
        Assert.Null(provider.GetService<IEmbeddingGenerator<string, Embedding<float>>>());
    }

    [Fact]
    public void CompleteEmbeddingConfigurationRegistersAGenerator()
    {
        // Arrange
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EMBEDDINGS_ENDPOINT"] = "https://example.test/embeddings",
            ["EMBEDDINGS_KEY"] = "private-test-value",
            ["EMBEDDINGS_MODEL"] = "synthetic",
            ["EMBEDDINGS_DIMENSIONS"] = "8"
        }).Build();
        // Act
        var (services, diagnostic) = BuildValidatedServices(configuration);
        using var provider = services;

        // Assert
        Assert.Null(diagnostic);
        Assert.NotNull(provider.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>());
    }

    [Fact]
    public async Task DefaultsFailClosedWithoutAProvider()
    {
        // Arrange
        using var services = new ServiceCollection().AddTayOsAiProviders().BuildServiceProvider();
        var factory = services.GetRequiredService<IAgentFactory>();

        // Act
        var failure = await Record.ExceptionAsync(() => factory.CreateAsync(Guid.NewGuid(), Request, default).AsTask());

        // Assert
        Assert.IsType<AiProviderNotConfiguredException>(failure);
        Assert.Null(services.GetService<IEmbeddingGenerator<string, Embedding<float>>>());
    }

    [Fact]
    public async Task ARegisteredAgentFactoryReplacesTheDefault()
    {
        // Arrange
        var agent = new FakeAIAgent("{\"category\":\"newsletter\"}");
        var agents = new FakeAgentFactory(agent);
        using var services = new ServiceCollection()
            .AddSingleton<IAgentFactory>(agents)
            .AddTayOsAiProviders()
            .BuildServiceProvider();
        var owner = Guid.NewGuid();

        // Act
        var created = await services.GetRequiredService<IAgentFactory>().CreateAsync(owner, Request, default);

        // Assert
        Assert.Same(agent, created);
        Assert.Equal((owner, Request), Assert.Single(agents.Requests));
    }

    [Fact]
    public void ARegisteredEmbeddingGeneratorReplacesTheDefault()
    {
        // Arrange
        var fake = new DeterministicEmbeddingGenerator();
        using var services = new ServiceCollection()
            .AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(fake)
            .AddTayOsAiProviders()
            .BuildServiceProvider();

        // Act
        var generator = services.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();

        // Assert
        Assert.Same(fake, generator);
    }

    [Fact]
    public async Task AFakeAgentReturnsTheFirstScriptedReplyAndRecordsThePrompt()
    {
        // Arrange
        var agent = new FakeAIAgent("{\"category\":\"newsletter\"}", new TimeoutException("synthetic outage"));

        // Act
        var reply = await agent.RunAsync("Synthetic subject");

        // Assert
        Assert.Equal("{\"category\":\"newsletter\"}", reply.Text);
        Assert.Equal("Synthetic subject", Assert.Single(Assert.Single(agent.Runs)).Text);
    }

    [Fact]
    public async Task ASecondFakeAgentRunCanFailAsScripted()
    {
        // Arrange
        var agent = new FakeAIAgent("{\"category\":\"newsletter\"}", new TimeoutException("synthetic outage"));
        await agent.RunAsync("Synthetic subject");

        // Act & Assert
        await Assert.ThrowsAsync<TimeoutException>(() => agent.RunAsync("Second synthetic subject"));
    }

    [Fact]
    public async Task FakeEmbeddingsAreStableForTheSameInputAndDifferForOtherInputs()
    {
        // Arrange
        var generator = new DeterministicEmbeddingGenerator();
        var reference = await new DeterministicEmbeddingGenerator().GenerateAsync(["alpha"]);

        // Act
        var vectors = await generator.GenerateAsync(["alpha", "beta"]);

        // Assert
        Assert.Equal(reference[0].Vector.ToArray(), vectors[0].Vector.ToArray());
        Assert.NotEqual(vectors[0].Vector.ToArray(), vectors[1].Vector.ToArray());
    }

    [Fact]
    public async Task FakeAgentHonorsCancellationBeforeConsumingItsScript()
    {
        // Arrange
        var agent = new FakeAIAgent("unused");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        // Act
        var failure = await Record.ExceptionAsync(() => agent.RunAsync("Synthetic subject", cancellationToken: cancelled.Token));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.Equal("unused", (await agent.RunAsync("Synthetic subject")).Text);
    }

    private static (ServiceProvider Provider, string? Diagnostic) BuildValidatedServices(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        var diagnostic = services.AddTayOsEmbeddings(configuration);
        return (services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }), diagnostic);
    }
}
