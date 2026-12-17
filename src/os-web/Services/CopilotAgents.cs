using System.Collections;
using Microsoft.Agents.AI;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

// SDK 2.0 marks the session token provider (the only per-session token refresh), permission decisions, structured
// output and the extension switch as evaluation APIs. They are pinned with the exact SDK version and covered by tests.
#pragma warning disable MCPSDK001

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
public sealed record GitHubAuthorization(string AccessToken, DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"GitHubAuthorization {{ ExpiresAt = {ExpiresAt} }}";
}

/// <summary>
/// Supplies the signed-in owner's own GitHub authorization for Copilot (#56). Implementations must throw
/// <see cref="GitHubAuthorizationRequiredException"/> when the owner hasn't connected GitHub or the grant can't be
/// renewed; they must never return a shared, maintainer or ambient credential. A returned authorization stays valid
/// for at least <see cref="CopilotAgentFactory.MinimumTokenLifetime"/>.
/// </summary>
public interface IGitHubAuthorizationProvider
{
    ValueTask<GitHubAuthorization> GetAsync(Guid ownerId, CancellationToken cancellationToken);

    /// <summary>Copilot rejected <paramref name="authorization"/>, so the owner must reconnect GitHub.</summary>
    ValueTask RejectAsync(Guid ownerId, GitHubAuthorization authorization, CancellationToken cancellationToken);
}

/// <summary>Used when the GitHub App isn't configured: every Copilot job asks the owner to connect GitHub.</summary>
internal sealed class UnconfiguredGitHubAuthorizationProvider : IGitHubAuthorizationProvider
{
    public ValueTask<GitHubAuthorization> GetAsync(Guid ownerId, CancellationToken cancellationToken) =>
        throw new GitHubAuthorizationRequiredException();

    public ValueTask RejectAsync(Guid ownerId, GitHubAuthorization authorization, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;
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

/// <summary>The final reply of one Copilot turn.</summary>
internal sealed record CopilotTurn(string? Text, bool RequestedTools);

/// <summary>Runs one Copilot turn for <paramref name="prompt"/>; the Copilot SDK session lives only for that turn.</summary>
internal delegate Task<CopilotTurn> CopilotTurnRunner(string prompt, CancellationToken cancellationToken);

/// <summary>
/// Creates owner-scoped <see cref="AIAgent"/>s backed by the Copilot SDK (v2). This is the only type that touches
/// Copilot SDK configuration. Each turn runs in its own session with empty mode, the <see cref="CopilotToolPolicy"/>
/// allowlist, the owner's own GitHub authorization (renewed per session through a token provider), a strict
/// response schema and the caller's cancellation.
/// </summary>
internal sealed class CopilotAgentFactory(IGitHubAuthorizationProvider authorization, IOptions<CopilotOptions> options,
    TimeProvider time)
    : IAgentFactory, IAsyncDisposable
{
    /// <summary>The Copilot runtime requires more than an hour to remain on a token after it validates it.</summary>
    internal static readonly TimeSpan MinimumTokenLifetime = TimeSpan.FromMinutes(65);

    private const string GitHubHost = "github.com";
    private static readonly TimeSpan AbortTimeout = TimeSpan.FromSeconds(5);

    // Passed to the runtime process so it can run; anything else, including GH_TOKEN, GITHUB_TOKEN and other ambient
    // GitHub credentials, is withheld.
    private static readonly string[] RuntimeEnvironmentAllowlist =
    [
        "PATH", "SystemRoot", "windir", "SystemDrive", "TEMP", "TMP", "TMPDIR", "LANG", "LC_ALL",
        "HTTPS_PROXY", "https_proxy", "HTTP_PROXY", "http_proxy", "NO_PROXY", "no_proxy", "SSL_CERT_FILE", "SSL_CERT_DIR"
    ];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile CopilotClient? _client;

    public async ValueTask<AIAgent> CreateAsync(Guid ownerId, AgentRequest request, CancellationToken cancellationToken)
    {
        // Fail before starting the runtime when the owner has no usable GitHub authorization.
        EnsureUsable(await authorization.GetAsync(ownerId, cancellationToken));
        var client = await GetClientAsync(cancellationToken);
        var state = new CopilotSessionErrors();
        return new CopilotAgent(request.Name, (prompt, ct) => RunTurnAsync(client, ownerId, request, state, prompt, ct), state,
            ct => state.Authorization is { } rejected ? authorization.RejectAsync(ownerId, rejected, ct) : ValueTask.CompletedTask);
    }

    private async Task<CopilotTurn> RunTurnAsync(CopilotClient client, Guid ownerId, AgentRequest request,
        CopilotSessionErrors state, string prompt, CancellationToken cancellationToken)
    {
        await using var session = await client.CreateSessionAsync(CreateSessionOptions(ownerId, request, state, cancellationToken),
            cancellationToken);
        try
        {
            var reply = await session.SendAndWaitAsync(
                new MessageOptions { Prompt = prompt, ResponseSchema = request.ResponseSchema }, options.Value.RunTimeout,
                cancellationToken);
            return new CopilotTurn(reply?.Data.Content, reply?.Data.ToolRequests?.Any() == true);
        }
        catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
        {
            // Waiting stops on cancellation or timeout, but the runtime keeps working until it is aborted.
            await AbortQuietlyAsync(session);
            throw;
        }
    }

    private async Task AbortQuietlyAsync(CopilotSession session)
    {
        try
        {
            await session.AbortAsync(CancellationToken.None).WaitAsync(AbortTimeout, time);
        }
        catch (Exception)
        {
            // The session is disposed next; a failed abort leaves nothing for this job to clean up.
        }
    }

    /// <summary>The complete Copilot session configuration. Everything not needed for a tool-free JSON reply is off.</summary>
    internal CreateSessionOptions CreateSessionOptions(Guid ownerId, AgentRequest request, CopilotSessionErrors state,
        CancellationToken cancellationToken) => new()
    {
        Model = options.Value.Model,
        SystemMessage = new SystemMessageConfig { Mode = SystemMessageMode.Append, Content = request.Instructions },
        EnableConfigDiscovery = false,
        Tools = new SessionToolOptions { AvailableTools = [.. CopilotToolPolicy.AllowedTools] },
        Permissions = new SessionPermissionOptions
        {
            OnRequest = (_, _) =>
            {
                state.RecordToolAttempt();
                return Task.FromResult(PermissionDecision.Reject("Taylor OS does not allow Copilot tools."));
            }
        },
        Hooks = new SessionHookOptions
        {
            EnableRepositoryHooks = false,
            EnableHostHooks = false,
            Handlers = new SessionHooks
            {
                OnPreToolUse = (input, _) =>
                {
                    var allowed = CopilotToolPolicy.IsAllowed(input.ToolName);
                    if (!allowed)
                    {
                        state.RecordToolAttempt();
                    }

                    return Task.FromResult<PreToolUseHookOutput?>(new PreToolUseHookOutput
                    {
                        PermissionDecision = allowed ? "allow" : "deny",
                        PermissionDecisionReason = "Taylor OS only allows host-owned tools."
                    });
                }
            }
        },
        Skills = new SessionSkillOptions { Enabled = false },
        Extensions = new SessionExtensionOptions { Enabled = false },
        Git = new SessionGitOptions { EnableHostGitOperations = false },
        Instructions = new CreateSessionInstructionOptions { SkipCustomInstructions = true },
        State = new SessionStateOptions { SkipEmbeddingRetrieval = true, EnableCrossSessionStore = false },
        GitHub = new SessionGitHubOptions
        {
            TelemetryEnabled = false,
            TokenProvider = args => ProvideTokenAsync(ownerId, args.Host, state, cancellationToken)
        },
        Events = new SessionEventOptions { Streaming = false, OnEvent = state.Observe }
    };

    /// <summary>
    /// Hands the runtime the owner's own token, renewed when needed, for github.com only. Failures reject the session
    /// rather than letting the runtime fall back to another credential.
    /// </summary>
    internal async Task<GitHubTokenProviderResult> ProvideTokenAsync(Guid ownerId, string? host, CopilotSessionErrors state,
        CancellationToken cancellationToken)
    {
        if (!IsGitHubHost(host))
        {
            state.RecordFailure(new GitHubAuthorizationRequiredException());
            return GitHubTokenProviderResult.Cancel();
        }

        try
        {
            var grant = EnsureUsable(await authorization.GetAsync(ownerId, cancellationToken));
            state.Authorization = grant;
            return GitHubTokenProviderResult.FromToken(new GitHubToken
            {
                AccessToken = grant.AccessToken,
                ExpiresIn = (int)Math.Min(int.MaxValue, (grant.ExpiresAt - time.GetUtcNow()).TotalSeconds)
            });
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            state.RecordFailure(exception);
            return GitHubTokenProviderResult.Cancel();
        }
    }

    private GitHubAuthorization EnsureUsable(GitHubAuthorization grant) =>
        string.IsNullOrWhiteSpace(grant.AccessToken) || grant.ExpiresAt - time.GetUtcNow() < MinimumTokenLifetime
            ? throw new GitHubAuthorizationRequiredException()
            : grant;

    internal static bool IsGitHubHost(string? host)
    {
        if (string.IsNullOrEmpty(host))
        {
            return false;
        }

        var name = Uri.TryCreate(host, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            && uri.AbsolutePath is "" or "/" && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo)
            ? uri.Host
            : host;
        return string.Equals(name, GitHubHost, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The runtime process environment: only what it needs to run, never an ambient GitHub credential.</summary>
    internal static Dictionary<string, string> RuntimeEnvironment(IDictionary environment)
    {
        var allowed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in RuntimeEnvironmentAllowlist)
        {
            if (environment[name] is string value)
            {
                allowed[name] = value;
            }
        }

        // Disables Copilot-owned telemetry for this process, so mail jobs send nothing beyond the request itself.
        allowed["COPILOT_TELEMETRY_DISABLED"] = "true";
        return allowed;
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
                // A spawned runtime isolates a native runtime crash from the web host.
                var client = new CopilotClient(new CopilotClientOptions
                {
                    Mode = CopilotClientMode.Empty,
                    Runtime = RuntimeConnection.ForSpawnedStdio(
                        environment: RuntimeEnvironment(Environment.GetEnvironmentVariables()),
                        baseDirectory: options.Value.BaseDirectory ?? Path.Combine(Path.GetTempPath(), "tayos-copilot")),
                    GitHub = new ClientGitHubOptions { UseLoggedInUser = false }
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

/// <summary>
/// Records what one Copilot session reported without message text: its latest structured error, denied tool attempts,
/// a token-provider failure and the last authorization handed to the runtime.
/// </summary>
internal sealed class CopilotSessionErrors
{
    private volatile SessionErrorData? _error;
    private volatile Exception? _failure;
    private volatile bool _toolAttempted;
    private volatile GitHubAuthorization? _authorization;

    public bool ToolAttempted => _toolAttempted;

    public GitHubAuthorization? Authorization
    {
        get => _authorization;
        set => _authorization = value;
    }

    public void Observe(SessionEvent sessionEvent)
    {
        if (sessionEvent is SessionErrorEvent error)
        {
            _error = error.Data;
        }
    }

    public void RecordToolAttempt() => _toolAttempted = true;

    public void RecordFailure(Exception exception) => _failure = exception;

    public Exception Translate(Exception exception)
    {
        // A token-provider failure explains why the runtime rejected the session, so it wins.
        if (_failure is GitHubAuthorizationRequiredException or CopilotServiceException)
        {
            return _failure;
        }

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

/// <summary>
/// The <see cref="AIAgent"/> over one Copilot turn. It translates SDK failures into provider-neutral exceptions and fails
/// closed when the model tried to use a tool, even if the attempt was denied.
/// </summary>
internal sealed class CopilotAgent(string name, CopilotTurnRunner runTurn, CopilotSessionErrors state,
    Func<CancellationToken, ValueTask>? onAuthorizationRejected = null) : AIAgent
{
    public override string? Name => name;

    protected override ValueTask<AgentSession> CreateSessionCoreAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult<AgentSession>(new TurnSession());

    protected override ValueTask<System.Text.Json.JsonElement> SerializeSessionCoreAsync(AgentSession session,
        System.Text.Json.JsonSerializerOptions? jsonSerializerOptions = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Taylor OS Copilot sessions last one turn and are never persisted.");

    protected override ValueTask<AgentSession> DeserializeSessionCoreAsync(System.Text.Json.JsonElement serializedState,
        System.Text.Json.JsonSerializerOptions? jsonSerializerOptions = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Taylor OS Copilot sessions last one turn and are never persisted.");

    protected override async Task<AgentResponse> RunCoreAsync(IEnumerable<ChatMessage> messages,
        AgentSession? session = null, AgentRunOptions? options = null, CancellationToken cancellationToken = default)
    {
        var prompt = string.Join("\n", messages.Where(message => message.Role == ChatRole.User).Select(message => message.Text));
        CopilotTurn turn;
        try
        {
            turn = await runTurn(prompt, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var translated = state.Translate(exception);
            if (translated is CopilotServiceException { Failure: CopilotFailure.Entitlement } && onAuthorizationRejected is not null)
            {
                await onAuthorizationRejected(CancellationToken.None);
            }

            throw translated;
        }

        // A denied tool call still means the model tried to act, so the job fails closed.
        return state.ToolAttempted || turn.RequestedTools
            ? throw new AgentToolUseException()
            : new AgentResponse(new ChatMessage(ChatRole.Assistant, turn.Text ?? string.Empty));
    }

    protected override IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(IEnumerable<ChatMessage> messages,
        AgentSession? session = null, AgentRunOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Taylor OS Copilot jobs validate complete responses only.");

    private sealed class TurnSession : AgentSession;
}

public static class CopilotServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Copilot-backed <see cref="IAgentFactory"/>. The authorization provider comes from the GitHub
    /// App registration (<see cref="GitHubAuthorizationOAuth"/>); without one, Copilot jobs end in Reconnect with a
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
