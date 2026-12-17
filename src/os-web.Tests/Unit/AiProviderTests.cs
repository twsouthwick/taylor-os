using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Services;
using TayOs.Tests.Fakes;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class AiProviderTests
{
    private static readonly AgentRequest Request = new("classifier", "Classify synthetic mail.");

    [Fact]
    public async Task DefaultsFailClosedWithoutAProvider()
    {
        using var services = new ServiceCollection().AddTayOsAiProviders().BuildServiceProvider();

        await Assert.ThrowsAsync<AiProviderNotConfiguredException>(async () =>
            await services.GetRequiredService<IAgentFactory>().CreateAsync(Guid.NewGuid(), Request, default));
        await Assert.ThrowsAsync<AiProviderNotConfiguredException>(() =>
            services.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>().GenerateAsync(["synthetic"]));
    }

    [Fact]
    public async Task RegisteredFakesReplaceTheDefaults()
    {
        var agent = new FakeAIAgent("{\"category\":\"newsletter\"}", new TimeoutException("synthetic outage"));
        var agents = new FakeAgentFactory(agent);
        using var services = new ServiceCollection()
            .AddSingleton<IAgentFactory>(agents)
            .AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new DeterministicEmbeddingGenerator())
            .AddTayOsAiProviders()
            .BuildServiceProvider();
        var owner = Guid.NewGuid();

        var created = await services.GetRequiredService<IAgentFactory>().CreateAsync(owner, Request, default);
        Assert.Equal("{\"category\":\"newsletter\"}", (await created.RunAsync("Synthetic subject")).Text);
        await Assert.ThrowsAsync<TimeoutException>(() => created.RunAsync("Second synthetic subject"));
        Assert.Equal((owner, Request), Assert.Single(agents.Requests));
        Assert.Equal("Synthetic subject", Assert.Single(agent.Runs[0]).Text);

        var generator = services.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>();
        var first = await generator.GenerateAsync(["alpha", "beta"]);
        var again = await new DeterministicEmbeddingGenerator().GenerateAsync(["alpha"]);
        Assert.Equal(first[0].Vector.ToArray(), again[0].Vector.ToArray());
        Assert.NotEqual(first[0].Vector.ToArray(), first[1].Vector.ToArray());
    }

    [Fact]
    public async Task FakeAgentHonorsCancellationBeforeConsumingItsScript()
    {
        var agent = new FakeAIAgent("unused");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            agent.RunAsync("Synthetic subject", cancellationToken: cancelled.Token));
        Assert.Equal("unused", (await agent.RunAsync("Synthetic subject")).Text);
    }
}
