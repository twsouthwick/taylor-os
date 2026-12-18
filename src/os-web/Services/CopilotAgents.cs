using System.Collections;
using System.ComponentModel;
using Microsoft.Agents.AI;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

// SDK 2.0 marks permission decisions, structured output and the extension switch as evaluation APIs. They are pinned with the exact SDK version and covered by tests.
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

    /// <summary>Optional path to the spawned runtime executable, from <c>COPILOT_CLI_PATH</c>.</summary>
    public string? CliPath { get; set; }

    /// <summary>
    /// The one GitHub token Copilot jobs run under, from the <c>COPILOT_GITHUB_TOKEN</c> environment variable (an AppHost
    /// secret parameter). It belongs to the server's operator, not the signed-in user, and is never logged or put in jobs.
    /// </summary>
    public string? GitHubToken { get; set; }

    public override string ToString() => nameof(CopilotOptions);
}

/// <summary>
/// The host-owned tool allowlist for Copilot sessions. No built-in tool is ever exposed: no shell, filesystem, MCP,
/// GitHub CLI or provider-write tools. A session gets only the host functions its <see cref="AgentRequest"/> defines,
/// such as agentic cleanup's read-only tools; most mail jobs send structured input and define none.
/// </summary>
internal static class CopilotToolPolicy
{
    public static IReadOnlyList<string> AllowedTools { get; } = [];

    public static bool IsAllowed(string? toolName) =>
        toolName is not null && AllowedTools.Contains(toolName, StringComparer.Ordinal);

    public static bool IsAllowed(string? toolName, AgentRequest request) => IsAllowed(toolName) || request.AllowsTool(toolName);

    /// <summary>The session's tool filter: only the request's own custom tools, never a built-in one.</summary>
    public static List<string> Available(AgentRequest request) => request.Tools.Count == 0
        ? [.. AllowedTools]
        : request.Tools.Aggregate(new ToolSet(), (set, tool) => set.AddCustom(tool.Name));

    /// <summary>The request's own host functions, the only tools a session can call.</summary>
    public static List<AIFunctionDeclaration> Definitions(AgentRequest request) => [.. request.Tools];

    /// <summary>
    /// Approves a permission request only when it's for one of the request's own host functions; every built-in,
    /// shell, file, URL, MCP or other permission request is rejected.
    /// </summary>
    public static bool Approves(PermissionRequest permission, AgentRequest request) =>
        permission is PermissionRequestCustomTool custom && request.AllowsTool(custom.ToolName);
}

/// <summary>The final reply of one Copilot turn.</summary>
internal sealed record CopilotTurn(string? Text, bool RequestedTools);

/// <summary>Runs one Copilot turn for <paramref name="prompt"/>; the Copilot SDK session lives only for that turn.</summary>
internal delegate Task<CopilotTurn> CopilotTurnRunner(string prompt, CancellationToken cancellationToken);

/// <summary>
/// Creates owner-scoped <see cref="AIAgent"/>s backed by the Copilot SDK (v2). This is the only type that touches
/// Copilot SDK configuration. Each turn runs in its own session with empty mode, the <see cref="CopilotToolPolicy"/>
/// allowlist, the server's configured GitHub token (<see cref="CopilotOptions.GitHubToken"/>), a strict
/// response schema and the caller's cancellation.
/// </summary>
internal sealed class CopilotAgentFactory(IOptions<CopilotOptions> options, TimeProvider time)
    : IAgentFactory, IAsyncDisposable
{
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
        // Fail before starting the runtime when the server has no GitHub token for Copilot.
        var token = ConfiguredToken(options.Value);
        var client = await GetClientAsync(token, cancellationToken);
        var state = new CopilotSessionErrors();
        return new CopilotAgent(request.Name, (prompt, ct) => RunTurnAsync(client, request, state, prompt, ct), state);
    }

    private async Task<CopilotTurn> RunTurnAsync(CopilotClient client, AgentRequest request,
        CopilotSessionErrors state, string prompt, CancellationToken cancellationToken)
    {
        await using var session = await client.CreateSessionAsync(CreateSessionOptions(request, state),
            cancellationToken);
        try
        {
            var reply = await session.SendAndWaitAsync(
                new MessageOptions { Prompt = prompt, ResponseSchema = request.ResponseSchema }, options.Value.RunTimeout,
                cancellationToken);
            // The final reply must not leave a tool call pending, and may only ever name the request's own tools.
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

    /// <summary>The complete Copilot session configuration. Everything not needed for the request's turn is off.</summary>
    internal CreateSessionOptions CreateSessionOptions(AgentRequest request, CopilotSessionErrors state) => new()
    {
        Model = options.Value.Model,
        SystemMessage = new SystemMessageConfig { Mode = SystemMessageMode.Append, Content = request.Instructions },
        EnableConfigDiscovery = false,
        Tools = new SessionToolOptions
        {
            AvailableTools = CopilotToolPolicy.Available(request),
            Definitions = request.Tools.Count == 0 ? null : CopilotToolPolicy.Definitions(request)
        },
        Permissions = new SessionPermissionOptions
        {
            OnRequest = (permission, _) =>
            {
                if (CopilotToolPolicy.Approves(permission, request))
                {
                    return Task.FromResult(PermissionDecision.ApproveOnce());
                }

                state.RecordToolAttempt();
                return Task.FromResult(PermissionDecision.Reject("Taylor OS only allows host-owned tools."));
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
                    var allowed = CopilotToolPolicy.IsAllowed(input.ToolName, request);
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
        GitHub = new SessionGitHubOptions { TelemetryEnabled = false },

        Events = new SessionEventOptions { Streaming = false, OnEvent = state.Observe }
    };

    /// <summary>The configured token, or <see cref="AiProviderNotConfiguredException"/> when Copilot isn't configured.</summary>
    internal static string ConfiguredToken(CopilotOptions options) =>
        options.GitHubToken is { Length: > 0 and <= 1024 } token && token.All(c => c is > ' ' and <= '~')
            ? token
            : throw new AiProviderNotConfiguredException("Copilot");

    /// <summary>The runtime process environment: only what it needs to run, never an ambient GitHub credential.</summary>
    internal static Dictionary<string, string> RuntimeEnvironment(IDictionary environment) =>
        RuntimeEnvironment(environment, OperatingSystem.IsWindows());

    /// <remarks>
    /// Windows variable names are case-insensitive and processes may see them in any case (for example
    /// <c>SYSTEMROOT</c>); without <c>SystemRoot</c> the runtime can't resolve DNS, so names match ignoring case there.
    /// </remarks>
    internal static Dictionary<string, string> RuntimeEnvironment(IDictionary environment, bool ignoreCase)
    {
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var allowed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in environment)
        {
            if (entry is { Key: string name, Value: string value }
                && RuntimeEnvironmentAllowlist.FirstOrDefault(allowedName => allowedName.Equals(name, comparison)) is { } canonical)
            {
                allowed[canonical] = value;
            }
        }

        // Disables Copilot-owned telemetry for this process, so mail jobs send nothing beyond the request itself.
        allowed["COPILOT_TELEMETRY_DISABLED"] = "true";
        return allowed;
    }

    private async ValueTask<CopilotClient> GetClientAsync(string token, CancellationToken cancellationToken)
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
                        path: options.Value.CliPath,
                        environment: RuntimeEnvironment(Environment.GetEnvironmentVariables()),
                        baseDirectory: options.Value.BaseDirectory ?? Path.Combine(Path.GetTempPath(), "tayos-copilot")),
                    // Only the configured token; the runtime never uses a stored sign-in or ambient GitHub credential.
                    GitHub = new ClientGitHubOptions { Token = token, UseLoggedInUser = false }
                });
                _client = await StartOrDisposeAsync(client, static async (c, ct) =>
                {
                    await c.StartAsync(ct);
                    // Check the token once, so a rejected token fails as an entitlement problem rather than being retried.
                    RequireAuthenticated(await c.GetAuthStatusAsync(ct));
                }, cancellationToken);
            }

            return _client;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Fails with <see cref="CopilotFailure.Entitlement"/> when the runtime didn't accept the configured token.</summary>
    internal static void RequireAuthenticated(GetAuthStatusResponse? status)
    {
        if (status is not { IsAuthenticated: true })
        {
            throw new CopilotServiceException(CopilotFailure.Entitlement);
        }
    }

    /// <summary>
    /// Starts <paramref name="resource"/> and disposes it if starting fails for any reason, including
    /// cancellation. Cancellation and already-classified failures are rethrown unchanged.
    /// </summary>
    internal static async Task<T> StartOrDisposeAsync<T>(T resource, Func<T, CancellationToken, Task> start,
        CancellationToken cancellationToken) where T : IAsyncDisposable
    {
        try
        {
            await start(resource, cancellationToken);
            return resource;
        }
        catch (Exception exception) when (exception is OperationCanceledException or CopilotServiceException)
        {
            await resource.DisposeAsync();
            throw;
        }
        catch (Exception exception)
        {
            await resource.DisposeAsync();
            throw new CopilotServiceException(
                IsMissingRuntime(exception) ? CopilotFailure.RuntimeMissing : CopilotFailure.Unavailable, exception);
        }
    }

    // SDK 2.0.15 reports missing bundled files in its message; a missing explicit executable can fail at process spawn.
    private static bool IsMissingRuntime(Exception exception) => exception switch
    {
        Win32Exception { NativeErrorCode: 2 or 3 } => true,
        InvalidOperationException { Message: var message } =>
            message.StartsWith("Copilot runtime wrapper not found at ", StringComparison.Ordinal)
            || (message.StartsWith("Copilot runtime wrapper at ", StringComparison.Ordinal)
                && message.Contains(" is missing its adjacent runtime.node at ", StringComparison.Ordinal)),
        _ => false
    };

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
/// Records what one Copilot session reported without message text: its latest structured error and denied tool attempts.
/// </summary>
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
            _ when IsTokenRejection(exception) => CopilotFailure.Entitlement,
            _ when exception is TimeoutException => CopilotFailure.Timeout,
            _ => CopilotFailure.Unavailable
        };
        return new CopilotServiceException(failure, exception);
    }

    /// <remarks>
    /// The runtime rejects a token it can't use for Copilot (for example an account without Copilot) when the session
    /// is created, as a generic JSON-RPC internal error whose message says "Authentication failed". Only its message tells
    /// it apart from an outage, so anything else stays <see cref="CopilotFailure.Unavailable"/>.
    /// </remarks>
    private static bool IsTokenRejection(Exception exception) =>
        exception is RemoteRpcException { Message: var message }
        && message.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The <see cref="AIAgent"/> over one Copilot turn. It translates SDK failures into provider-neutral exceptions and fails
/// closed when the model tried to use a tool, even if the attempt was denied.
/// </summary>
internal sealed class CopilotAgent(string name, CopilotTurnRunner runTurn, CopilotSessionErrors state) : AIAgent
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
            throw state.Translate(exception);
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
    internal const string GitHubTokenVariable = "COPILOT_GITHUB_TOKEN";
    /// <summary>
    /// Registers the Copilot-backed <see cref="IAgentFactory"/>. Copilot jobs run under the server's one GitHub token from
    /// <c>COPILOT_GITHUB_TOKEN</c>; without it they fail with a "Copilot isn't configured" message. Test fakes registered
    /// earlier take precedence.
    /// </summary>
    public static IServiceCollection AddTayOsCopilot(this IServiceCollection services)
    {
        services.AddOptions<CopilotOptions>()
            .BindConfiguration("Copilot")
            .Configure<IConfiguration>((options, configuration) =>
            {
                options.GitHubToken ??= configuration[GitHubTokenVariable] is { Length: > 0 } token ? token : null;
                options.CliPath ??= configuration["COPILOT_CLI_PATH"] is { Length: > 0 } path ? path : null;
            })
            .Validate(options => options.RunTimeout > TimeSpan.Zero, "Copilot:RunTimeout must be positive.")
            .ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IAgentFactory, CopilotAgentFactory>();
        return services;
    }
}
