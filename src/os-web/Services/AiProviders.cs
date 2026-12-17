using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Services;

public sealed record AgentRequest(string Name, string Instructions);

/// <summary>
/// The single owner-scoped boundary for creating Copilot-backed agents (#79). Callers depend on
/// <see cref="AIAgent"/>, never on Copilot SDK types, so tests can substitute a deterministic fake.
/// </summary>
public interface IAgentFactory
{
    ValueTask<AIAgent> CreateAsync(Guid ownerId, AgentRequest request, CancellationToken cancellationToken);
}

public sealed class AiProviderNotConfiguredException(string provider)
    : InvalidOperationException($"{provider} is not configured for Taylor OS.");

internal sealed class UnconfiguredAgentFactory : IAgentFactory
{
    public ValueTask<AIAgent> CreateAsync(Guid ownerId, AgentRequest request, CancellationToken cancellationToken) =>
        throw new AiProviderNotConfiguredException("Copilot");
}

internal sealed class UnconfiguredEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new AiProviderNotConfiguredException("Embeddings");

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}

public static class AiProviderServiceCollectionExtensions
{
    /// <summary>
    /// Registers fail-closed defaults for the Copilot agent factory and the embedding generator.
    /// Real providers (and test fakes) registered earlier take precedence.
    /// </summary>
    public static IServiceCollection AddTayOsAiProviders(this IServiceCollection services)
    {
        services.TryAddSingleton<IAgentFactory, UnconfiguredAgentFactory>();
        services.TryAddSingleton<IEmbeddingGenerator<string, Embedding<float>>, UnconfiguredEmbeddingGenerator>();
        return services;
    }
}
