using GitHub.Copilot;
using GitHub.Copilot.Rpc;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace TayOs.Services;

public sealed class CopilotOptions
{
    /// <summary>Optional model override. When unset, the Copilot runtime default applies.</summary>
    public string? Model { get; set; }

    /// <summary>Upper bound for one Copilot turn. A timeout is retried like other transient failures.</summary>
    public TimeSpan RunTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Runtime state directory required by empty mode. Defaults to a per-host temporary folder.</summary>
    public string? BaseDirectory { get; set; }
}

/// <summary>A per-user GitHub token for Copilot. It is never persisted in job payloads or logged.</summary>
public sealed record GitHubAuthorization(string AccessToken, DateTimeOffset? ExpiresAt)
{
    public override string ToString() => $"GitHubAuthorization {{ ExpiresAt = {ExpiresAt} }}";
}

/// <summary>
/// Supplies the signed-in owner's own GitHub authorization for Copilot (#56). Implementations must throw
/// <see cref="GitHubAuthorizationRequiredException"/> when the owner hasn't connected GitHub or the grant
/// expired; they must never return a shared, maintainer or ambient credential.
/// </summary>
public interface IGitHubAuthorizationProvider
{
    ValueTask<GitHubAuthorization> GetAsync(Guid ownerId, CancellationToken cancellationToken);
}

/// <summary>Production default until the GitHub App authorization flow ships (#56).</summary>
internal sealed class UnconfiguredGitHubAuthorizationProvider : IGitHubAuthorizationProvider
{
    public ValueTask<GitHubAuthorization> GetAsync(Guid ownerId, CancellationToken cancellationToken) =>
        throw new GitHubAuthorizationRequiredException();
}

/// <summary>
/// The host-owned tool allowlist for Copilot sessions. Mail jobs send structured input and need no tools,
/// so the list is empty: no shell, filesystem, MCP, GitHub CLI or provider-write tools are ever exposed.
/// </summary>
internal static class CopilotToolPolicy
{
    public static IReadOnlyList<string> AllowedTools { get; } = [];

    public static bool IsAllowed(string? toolName) =>
        toolName is not null && AllowedTools.Contains(toolName, StringComparer.Ordinal);
}

/// <summary>
/// Creates owner-scoped <see cref="AIAgent"/>s from the Copilot SDK with <c>copilotClient.AsAIAgent(...)</c>.
/// This is the only type that touches Copilot SDK session configuration. Each agent uses empty mode, the
/// <see cref="CopilotToolPolicy"/> allowlist, the owner's own GitHub authorization and the caller's
/// cancellation token.
/// </summary>
internal sealed class CopilotAgentFactory(IGitHubAuthorizationProvider authorization, IOptions<CopilotOptions> options,
    TimeProvider time)
    : IAgentFactory, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile CopilotClient? _client;

    public async ValueTask<AIAgent> CreateAsync(Guid ownerId, AgentRequest request, CancellationToken cancellationToken)
    {
        // Fail before starting the runtime when the owner has no GitHub authorization. Sessions are short-lived
        // (one per job), so the token is fixed for the session rather than refreshed mid-run.
        var grant = await authorization.GetAsync(ownerId, cancellationToken);
        if (string.IsNullOrWhiteSpace(grant.AccessToken) || grant.ExpiresAt <= time.GetUtcNow())
        {
            throw new GitHubAuthorizationRequiredException();
        }

        var client = await GetClientAsync(cancellationToken);
        var errors = new CopilotSessionErrors();
        var config = new SessionConfig
        {
            Model = options.Value.Model,
            Streaming = false,
            GitHubToken = grant.AccessToken,
            SystemMessage = new SystemMessageConfig { Mode = SystemMessageMode.Append, Content = request.Instructions },
            AvailableTools = [.. CopilotToolPolicy.AllowedTools],
            // PermissionDecision is an evaluation API in SDK 1.0.34; rejecting every request is the safe default.
#pragma warning disable GHCP001
            OnPermissionRequest = (_, _) => Task.FromResult(PermissionDecision.Reject("Taylor OS does not allow Copilot tools.")),
#pragma warning restore GHCP001
            Hooks = new SessionHooks
            {
                OnPreToolUse = (input, _) =>
                {
                    var allowed = CopilotToolPolicy.IsAllowed(input.ToolName);
                    if (!allowed)
                    {
                        errors.RecordToolAttempt();
                    }

                    return Task.FromResult<PreToolUseHookOutput?>(new PreToolUseHookOutput
                    {
                        PermissionDecision = allowed ? "allow" : "deny",
                        PermissionDecisionReason = "Taylor OS only allows host-owned tools."
                    });
                }
            },
            SkipEmbeddingRetrieval = true,
            EnableSessionStore = false,
            EnableSessionTelemetry = false,
            EnableSkills = false,
            EnableConfigDiscovery = false,
            EnableHostGitOperations = false,
            OnEvent = errors.Observe
        };

        return new CopilotAgent(client.AsAIAgent(config, ownsClient: false, name: request.Name), errors);
    }

    private async ValueTask<CopilotClient> GetClientAsync(CancellationToken cancellationToken)
    {
        if (_client is { } existing)
        {
            return existing;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_client is null)
            {
                var client = new CopilotClient(new CopilotClientOptions
                {
                    Mode = CopilotClientMode.Empty,
                    BaseDirectory = options.Value.BaseDirectory ?? Path.Combine(Path.GetTempPath(), "tayos-copilot"),
                    UseLoggedInUser = false
                });
                _client = await StartOrDisposeAsync(client, static (c, ct) => c.StartAsync(ct), cancellationToken);
            }

            return _client;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Starts <paramref name="resource"/> and disposes it if starting fails for any reason, including
    /// cancellation. Cancellation is rethrown unchanged; other failures become <see cref="CopilotFailure.Unavailable"/>.
    /// </summary>
    internal static async Task<T> StartOrDisposeAsync<T>(T resource, Func<T, CancellationToken, Task> start,
        CancellationToken cancellationToken) where T : IAsyncDisposable
    {
        try
        {
            await start(resource, cancellationToken);
            return resource;
        }
        catch (OperationCanceledException)
        {
            await resource.DisposeAsync();
            throw;
        }
        catch (Exception exception)
        {
            await resource.DisposeAsync();
            throw new CopilotServiceException(CopilotFailure.Unavailable, exception);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null)
        {
            await _client.DisposeAsync();
        }

        _gate.Dispose();
    }
}

/// <summary>Records structured session errors (no message text) to translate SDK failures.</summary>
internal sealed class CopilotSessionErrors
{
    private volatile SessionErrorData? _error;
    private volatile bool _toolAttempted;

    public bool ToolAttempted => _toolAttempted;

    public void Observe(SessionEvent sessionEvent)
    {
        if (sessionEvent is SessionErrorEvent error)
        {
            _error = error.Data;
        }
    }

    public void RecordToolAttempt() => _toolAttempted = true;

    public Exception Translate(Exception exception)
    {
        var failure = (_error?.ErrorType, _error?.StatusCode) switch
        {
            ("authentication" or "authorization", _) or (_, 401 or 403) => CopilotFailure.Entitlement,
            ("quota", _) => CopilotFailure.Quota,
            ("rate_limit", _) or (_, 429) => CopilotFailure.RateLimited,
            ("policy", _) => CopilotFailure.Blocked,
            ("context_limit", _) => CopilotFailure.ContextLimit,
            _ when exception is TimeoutException => CopilotFailure.Timeout,
            _ => CopilotFailure.Unavailable
        };
        return new CopilotServiceException(failure, exception);
    }
}

/// <summary>Translates Copilot SDK failures into provider-neutral exceptions and owns the inner agent.</summary>
internal sealed class CopilotAgent(AIAgent inner, CopilotSessionErrors errors) : DelegatingAIAgent(inner), IAsyncDisposable
{
    protected override async Task<AgentResponse> RunCoreAsync(IEnumerable<ChatMessage> messages,
        AgentSession? session = null, AgentRunOptions? options = null, CancellationToken cancellationToken = default)
    {
        AgentResponse response;
        try
        {
            response = await base.RunCoreAsync(messages, session, options, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw errors.Translate(exception);
        }

        // A denied tool call still means the model tried to act, so the job fails closed.
        return errors.ToolAttempted ? throw new AgentToolUseException() : response;
    }

    protected override IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(IEnumerable<ChatMessage> messages,
        AgentSession? session = null, AgentRunOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Taylor OS Copilot jobs validate complete responses only.");

    public async ValueTask DisposeAsync()
    {
        if (InnerAgent is IAsyncDisposable disposable)
        {
            await disposable.DisposeAsync();
        }
    }
}

public static class CopilotServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Copilot-backed <see cref="IAgentFactory"/>. Until the per-user GitHub authorization flow
    /// ships (#56), the authorization provider is unconfigured, so Copilot jobs end in Reconnect with a
    /// "connect GitHub" message. Test fakes registered earlier take precedence.
    /// </summary>
    public static IServiceCollection AddTayOsCopilot(this IServiceCollection services)
    {
        services.AddOptions<CopilotOptions>()
            .BindConfiguration("Copilot")
            .Validate(options => options.RunTimeout > TimeSpan.Zero, "Copilot:RunTimeout must be positive.")
            .ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IGitHubAuthorizationProvider, UnconfiguredGitHubAuthorizationProvider>();
        services.TryAddSingleton<IAgentFactory, CopilotAgentFactory>();
        return services;
    }
}
