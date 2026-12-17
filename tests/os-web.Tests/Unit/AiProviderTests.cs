using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Fakes;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class AiProviderTests
{
    private static readonly AgentRequest Request = new("classifier", "Classify synthetic mail.");

    [Fact]
    public void EmbeddingConfigurationIsOptInAndDiagnosesMissingFieldsWithoutSecrets()
    {
        var empty = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var partial = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EMBEDDINGS_ENDPOINT"] = "https://example.test/embeddings",
            ["EMBEDDINGS_KEY"] = "private-test-value"
        }).Build();
        var complete = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EMBEDDINGS_ENDPOINT"] = "https://example.test/embeddings",
            ["EMBEDDINGS_KEY"] = "private-test-value",
            ["EMBEDDINGS_MODEL"] = "synthetic",
            ["EMBEDDINGS_DIMENSIONS"] = "8"
        }).Build();
        var (off, offDiagnostic) = BuildValidatedServices(empty);
        using (off)
        {
            Assert.Null(offDiagnostic);
            AssertEmbeddingsDisabled(off);
        }

        var (disabled, diagnostic) = BuildValidatedServices(partial);
        using (disabled)
        {
            Assert.Contains("EMBEDDINGS_MODEL", diagnostic);
            Assert.DoesNotContain("private-test-value", diagnostic);
            AssertEmbeddingsDisabled(disabled);
        }

        var (enabled, enabledDiagnostic) = BuildValidatedServices(complete);
        using var configured = enabled;
        using var scope = configured.CreateScope();
        Assert.Null(enabledDiagnostic);
        Assert.NotNull(configured.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<EmbedMessagesJobHandler>());
        Assert.Equal(JobKind.EmbedMessages, Assert.Single(configured.GetServices<JobHandlerRegistration>()).Kind);

        static (ServiceProvider Provider, string? Diagnostic) BuildValidatedServices(IConfiguration configuration)
        {
            var services = new ServiceCollection();
            services.AddDbContextFactory<TayOsDbContext>(options => options.UseNpgsql(o => o.UseVector()));
            services.AddSingleton<OwnerScopedDbContextFactory>();
            services.AddPostgresDataProtection(configuration, isDevelopment: true);
            var diagnostic = services.AddTayOsEmbeddings(configuration);
            return (services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }), diagnostic);
        }

        static void AssertEmbeddingsDisabled(ServiceProvider provider)
        {
            using var scope = provider.CreateScope();
            Assert.Null(scope.ServiceProvider.GetService<EmbedMessagesJobHandler>());
            Assert.Null(provider.GetService<IEmbeddingGenerator<string, Embedding<float>>>());
            Assert.DoesNotContain(provider.GetServices<JobHandlerRegistration>(), h => h.Kind == JobKind.EmbedMessages);
        }
    }

    [Fact]
    public async Task DefaultsFailClosedWithoutAProvider()
    {
        using var services = new ServiceCollection().AddTayOsAiProviders().BuildServiceProvider();

        await Assert.ThrowsAsync<AiProviderNotConfiguredException>(async () =>
            await services.GetRequiredService<IAgentFactory>().CreateAsync(Guid.NewGuid(), Request, default));
        Assert.Null(services.GetService<IEmbeddingGenerator<string, Embedding<float>>>());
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
