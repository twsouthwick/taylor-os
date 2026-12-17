using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Services;

/// <summary>
/// One kind of Copilot work. <paramref name="ResponseSchema"/> is a strict JSON Schema for the reply; callers still
/// validate every reply because the schema is a request to the model, not a guarantee.
/// </summary>
public sealed record AgentRequest(string Name, string Instructions, JsonElement? ResponseSchema = null);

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

/// <summary>
/// The owner has no usable GitHub authorization for Copilot. Raised before any Copilot runtime starts, and
/// never answered with a service, maintainer or ambient credential instead.
/// </summary>
public sealed class GitHubAuthorizationRequiredException()
    : InvalidOperationException("Connect GitHub with a Copilot-enabled account to run Copilot jobs.");

public enum CopilotFailure
{
    /// <summary>Authentication failed, or the account has no Copilot entitlement.</summary>
    Entitlement,
    Quota,
    RateLimited,
    /// <summary>Copilot blocked the request under content or organization policy.</summary>
    Blocked,
    ContextLimit,
    Timeout,
    Unavailable
}

/// <summary>A provider-neutral Copilot failure, so handlers can map it without Copilot SDK types.</summary>
public sealed class CopilotServiceException(CopilotFailure failure, Exception? innerException = null)
    : Exception($"Copilot failed: {failure}.", innerException)
{
    public CopilotFailure Failure { get; } = failure;
}

/// <summary>The agent tried to call a tool outside the host-owned allowlist; the attempt was denied.</summary>
public sealed class AgentToolUseException() : InvalidOperationException("The agent attempted to use a tool.");

internal sealed class UnconfiguredAgentFactory : IAgentFactory
{
    public ValueTask<AIAgent> CreateAsync(Guid ownerId, AgentRequest request, CancellationToken cancellationToken) =>
        throw new AiProviderNotConfiguredException("Copilot");
}

public static class AiProviderServiceCollectionExtensions
{
    /// <summary>
    /// Registers the fail-closed Copilot agent factory. Embeddings have no default registration.
    /// </summary>
    public static IServiceCollection AddTayOsAiProviders(this IServiceCollection services)
    {
        services.TryAddSingleton<IAgentFactory, UnconfiguredAgentFactory>();
        return services;
    }
}
