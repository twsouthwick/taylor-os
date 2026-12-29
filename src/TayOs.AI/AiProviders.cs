using System.Text.Json;
using Microsoft.Agents.AI;

namespace TayOs.Ai;

/// <summary>
/// One kind of Copilot work. <paramref name="ResponseSchema"/> is a strict JSON Schema for the reply; callers still
/// validate every reply because the schema is a request to the model, not a guarantee.
/// </summary>
internal sealed record AgentRequest(string Name, string Instructions, JsonElement? ResponseSchema = null)
{
    /// <summary>
    /// Host-owned functions the agent may call during its turn, and the only tools it gets. Each one must be read-only or
    /// only record a proposal in memory; the agent's turn fails closed on any other tool. Empty means no tools.
    /// </summary>
    public IReadOnlyList<AIFunction> Tools { get; init; } = [];

    internal bool DiscardSessionFiles { get; init; }
    internal bool SuppressSessionJournal { get; init; }
    internal TimeSpan? TurnTimeout { get; init; }

    /// <summary>Whether <paramref name="toolName"/> is one of this request's own tools.</summary>
    public bool AllowsTool(string? toolName) => toolName is not null && Tools.Any(tool => tool.Name == toolName);
}

/// <summary>
/// Creates the one-turn Copilot <see cref="AIAgent"/> behind <see cref="CopilotChatClient"/> (#79). Modules use
/// <see cref="IChatClient"/> and never see this seam. It stays because <c>Microsoft.Extensions.AI</c> has no factory for
/// per-request agents: each turn needs its own Copilot session with the request's tools and schema, and session journaling
/// decorates the agent and its tools here. Tests substitute a deterministic fake.
/// </summary>
internal interface IAgentFactory
{
    ValueTask<AIAgent> CreateAsync(Guid ownerId, AgentRequest request, CancellationToken cancellationToken);
}

internal sealed class AiProviderNotConfiguredException(string provider)
    : InvalidOperationException($"{provider} is not configured for Taylor OS.");

internal enum CopilotFailure
{
    /// <summary>The configured GitHub token was rejected, or its account has no Copilot entitlement.</summary>
    Entitlement,
    Quota,
    RateLimited,
    /// <summary>Copilot blocked the request under content or organization policy.</summary>
    Blocked,
    ContextLimit,
    Timeout,
    Unavailable,
    RuntimeMissing
}

/// <summary>A provider-neutral Copilot failure, so handlers can map it without Copilot SDK types.</summary>
internal sealed class CopilotServiceException(CopilotFailure failure, Exception? innerException = null)
    : Exception($"Copilot failed: {failure}.", innerException)
{
    public CopilotFailure Failure { get; } = failure;
}

/// <summary>The agent tried to call a tool outside the host-owned allowlist; the attempt was denied.</summary>
internal sealed class AgentToolUseException() : InvalidOperationException("The agent attempted to use a tool.");

internal sealed class UnconfiguredAgentFactory : IAgentFactory
{
    public ValueTask<AIAgent> CreateAsync(Guid ownerId, AgentRequest request, CancellationToken cancellationToken) =>
        throw new AiProviderNotConfiguredException("Copilot");
}

internal static class AiProviderServiceCollectionExtensions
{
    /// <summary>
    /// Registers the fail-closed Copilot agent factory. Embeddings have no default registration.
    /// </summary>
    internal static IServiceCollection AddTayOsAiProviders(this IServiceCollection services)
    {
        services.TryAddSingleton<IAgentFactory, UnconfiguredAgentFactory>();
        return services;
    }
}
