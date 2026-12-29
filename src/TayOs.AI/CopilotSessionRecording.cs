using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Agents.AI;
using Microsoft.Extensions.Options;

namespace TayOs.Ai;

/// <summary>
/// Records the Copilot sessions a job attempt runs (#263). The job worker begins an attempt around each handler run;
/// agents created by <see cref="IAgentFactory"/> during it are journaled under the job's owner, through the store on that
/// owner's opened user. Agents created outside a job attempt aren't recorded.
/// </summary>
internal sealed class CopilotSessionJournal(IOwnerScopeFactory scopes, IOptions<CopilotOptions> copilot,
    ITransientFailureDetector failures, ILogger<CopilotSessionJournal> logger) : IJobExecutionJournal
{
    private static readonly AsyncLocal<CopilotSessionAttempt?> Current = new();

    internal static CopilotSessionAttempt? Active => Current.Value;

    internal ILogger Logger => logger;

    internal IOwnerScopeFactory Scopes => scopes;

    internal ITransientFailureDetector Failures => failures;

    internal string? Model => copilot.Value.Model;

    /// <summary>Makes <paramref name="job"/>'s attempt the ambient one for the calling flow until it's disposed.</summary>
    public IDisposable Begin(Guid ownerId, Guid jobId, int attemptNumber)
    {
        var attempt = new CopilotSessionAttempt(this, ownerId, jobId, attemptNumber);
        Current.Value = attempt;
        return attempt;
    }

    internal static void End(CopilotSessionAttempt attempt)
    {
        if (ReferenceEquals(Current.Value, attempt))
        {
            Current.Value = null;
        }
    }
}

internal sealed class CopilotSessionAttempt(CopilotSessionJournal journal, Guid ownerId, Guid jobId, int attempt)
    : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IOpenTayOsUser? _user;
    private ICopilotSessionStore? _store;

    public Guid OwnerId => ownerId;
    public Guid JobId => jobId;
    public int Attempt => attempt;
    internal CopilotSessionJournal Journal => journal;

    /// <summary>The job owner's session store, from the owner's user opened when the first event is recorded.</summary>
    internal async ValueTask<ICopilotSessionStore> GetStoreAsync(CancellationToken ct)
    {
        if (_store is { } store)
        {
            return store;
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (_store is null)
            {
                var user = await journal.Scopes.OpenUserAsync(ownerId, ct);
                _user = user;
                _store = user.CopilotSessionStore;
            }

            return _store;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        CopilotSessionJournal.End(this);
        // The journal's Begin is synchronous, so the opened user is released synchronously when it supports it.
        if (_user is IDisposable user)
            user.Dispose();
        else
            _user?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _gate.Dispose();
    }
}

/// <summary>Decorates the registered <see cref="IAgentFactory"/> so agents created during a job attempt are journaled.</summary>
internal sealed class CopilotSessionRecordingAgentFactory(IAgentFactory inner, bool ownsInner) : IAgentFactory, IAsyncDisposable
{
    public async ValueTask<AIAgent> CreateAsync(Guid ownerId, AgentRequest request, CancellationToken cancellationToken)
    {
        if (CopilotSessionJournal.Active is not { } attempt)
        {
            return await inner.CreateAsync(ownerId, request, cancellationToken);
        }

        if (attempt.OwnerId != ownerId)
        {
            // Never run or record a job's Copilot session under another owner.
            throw new InvalidOperationException("A job can only run Copilot sessions for its own owner.");
        }

        if (request.SuppressSessionJournal)
        {
            return await inner.CreateAsync(ownerId, request, cancellationToken);
        }

        var recorder = new CopilotSessionRecorder(attempt, request.Name);
        var recorded = request.Tools.Count == 0
            ? request
            : request with { Tools = [.. request.Tools.Select(tool => new RecordingFunction(tool, recorder))] };
        return new RecordingAgent(await inner.CreateAsync(ownerId, recorded, cancellationToken), recorder);
    }

    public async ValueTask DisposeAsync()
    {
        if (ownsInner && inner is IAsyncDisposable disposable)
        {
            await disposable.DisposeAsync();
        }
        else if (ownsInner && inner is IDisposable syncDisposable)
        {
            syncDisposable.Dispose();
        }
    }

    private sealed class RecordingAgent(AIAgent inner, CopilotSessionRecorder recorder) : DelegatingAIAgent(inner), IAsyncDisposable
    {
        protected override async Task<AgentResponse> RunCoreAsync(IEnumerable<ChatMessage> messages,
            AgentSession? session = null, AgentRunOptions? options = null, CancellationToken cancellationToken = default)
        {
            var input = messages as IReadOnlyList<ChatMessage> ?? [.. messages];
            foreach (var message in input)
            {
                await RecordAsync(message, message.Role == ChatRole.User ? CopilotSessionEventType.UserMessage : null, cancellationToken);
            }

            AgentResponse response;
            try
            {
                response = await InnerAgent.RunAsync(input, session, options, cancellationToken);
            }
            catch (Exception exception)
            {
                await recorder.TryRecordAsync(CopilotSessionEventType.RunFailed, new JsonObject { ["error"] = ErrorCode(exception) });
                throw;
            }

            recorder.ThrowIfFailed();
            foreach (var message in response.Messages)
            {
                await RecordAsync(message, message.Role == ChatRole.Assistant ? CopilotSessionEventType.AssistantMessage : null,
                    cancellationToken);
            }

            return response;
        }

        protected override IAsyncEnumerable<AgentResponseUpdate> RunCoreStreamingAsync(IEnumerable<ChatMessage> messages,
            AgentSession? session = null, AgentRunOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Recorded Copilot sessions use complete responses only.");

        private async Task RecordAsync(ChatMessage message, CopilotSessionEventType? textType, CancellationToken ct)
        {
            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case TextContent { Text: var text } when textType is { } type:
                        if (text.Length > 0)
                        {
                            await recorder.RecordAsync(type, new JsonObject { ["text"] = text }, ct);
                        }
                        break;
                    case FunctionCallContent call when textType == CopilotSessionEventType.AssistantMessage:
                        await recorder.RecordAsync(CopilotSessionEventType.ToolCall,
                            new JsonObject { ["tool"] = RecordingFunction.SafeName(call.Name), ["arguments"] = RecordingFunction.ToJson(call.Arguments) }, ct);
                        break;
                    default:
                        // Content kinds and roles the journal doesn't understand are noted, never stored.
                        await recorder.RecordAsync(CopilotSessionEventType.ContentOmitted, new JsonObject { ["kind"] = "unsupported_content" }, ct);
                        break;
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (InnerAgent is IAsyncDisposable disposable)
            {
                await disposable.DisposeAsync();
            }
        }
    }

    private sealed class RecordingFunction(AIFunction inner, CopilotSessionRecorder recorder) : DelegatingAIFunction(inner)
    {
        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            var tool = SafeName(Name);
            await recorder.RecordAsync(CopilotSessionEventType.ToolCall,
                new JsonObject { ["tool"] = tool, ["arguments"] = ToJson(arguments) }, cancellationToken);
            object? result;
            try
            {
                result = await base.InvokeCoreAsync(arguments, cancellationToken);
            }
            catch (Exception exception)
            {
                await recorder.TryRecordAsync(CopilotSessionEventType.ToolFailed,
                    new JsonObject { ["tool"] = tool, ["error"] = ErrorCode(exception) });
                throw;
            }

            await recorder.RecordAsync(CopilotSessionEventType.ToolResult,
                new JsonObject { ["tool"] = tool, ["result"] = ToJson(result) }, cancellationToken);
            return result;
        }

        // Text that is serialized JSON keeps the journal's property-name redaction.
        private static JsonNode ContentJson(AIContent content) => content is TextContent { Text: var text }
            ? JsonValue.Create(CopilotSessionRedaction.RedactJson(text ?? ""))
            : new JsonObject { ["omitted"] = "binary" };

        internal static string SafeName(string? name) =>
            name is { Length: > 0 and <= 128 } && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-') ? name : "unknown";

        internal static JsonNode? ToJson(object? value)
        {
            // Binary tool content, such as an image, is never journaled: only its text parts are kept.
            switch (value)
            {
                case AIContent content:
                    return ContentJson(content);
                case IEnumerable<AIContent> contents:
                    return new JsonArray([.. contents.Select(ContentJson)]);
            }
            try
            {
                return value is null ? null : JsonSerializer.SerializeToNode(value, AIJsonUtilities.DefaultOptions);
            }
            catch (Exception exception) when (exception is NotSupportedException or JsonException or InvalidOperationException)
            {
                return CopilotSessionPayloads.Truncated;
            }
        }
    }

    internal static string ErrorCode(Exception exception) => exception switch
    {
        OperationCanceledException => "cancelled",
        AgentToolUseException => "tool_blocked",
        AiProviderNotConfiguredException => "not_configured",
        CopilotServiceException { Failure: var failure } => failure switch
        {
            CopilotFailure.Entitlement => "entitlement",
            CopilotFailure.Quota => "quota",
            CopilotFailure.RateLimited => "rate_limited",
            CopilotFailure.Blocked => "blocked",
            CopilotFailure.ContextLimit => "context_limit",
            CopilotFailure.Timeout => "timeout",
            CopilotFailure.RuntimeMissing => "runtime_missing",
            _ => "unavailable"
        },
        _ => "error"
    };
}

/// <summary>
/// Journals one agent's session. Events are appended one at a time in the order they're recorded; the session row is
/// created with the first event. After a failed or refused write the recorder stops and the run fails, so a journal never
/// has gaps.
/// </summary>
internal sealed class CopilotSessionRecorder(CopilotSessionAttempt attempt, string agent)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Guid? _sessionId;
    private long _sequence;
    private Exception? _failure;

    public async Task RecordAsync(CopilotSessionEventType type, JsonObject payload, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            ThrowIfFailed();
            try
            {
                var store = await attempt.GetStoreAsync(ct);
                _sessionId ??= await store.StartAsync(attempt.JobId, attempt.Attempt, agent, attempt.Journal.Model, ct);
                // A refused append (the session ended or was deleted) is a failed write: the run must not go on unrecorded.
                if (!await store.AppendAsync(_sessionId.Value, _sequence + 1, type, payload, ct))
                {
                    throw new InvalidOperationException("The Copilot session is no longer running.");
                }

                _sequence++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Only the exception type is logged: payloads never reach logs or telemetry.
                attempt.Journal.Logger.LogWarning("Could not save a Copilot session event for job {JobId} ({ExceptionType}).",
                    attempt.JobId, exception.GetType().Name);
                _failure = attempt.Journal.Failures.IsTransient(exception)
                    ? new TransientJobException("Taylor OS couldn't save the Copilot session.", "copilot_session_unsaved")
                    : new JobFailedException("copilot_session_unsaved",
                        "Taylor OS couldn't save the Copilot session, so the job stopped.");
                throw _failure;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Records a failure event without masking the exception that caused it.</summary>
    public async Task TryRecordAsync(CopilotSessionEventType type, JsonObject payload)
    {
        try
        {
            await RecordAsync(type, payload, CancellationToken.None);
        }
        catch (JobFailureException)
        {
        }
    }

    public void ThrowIfFailed()
    {
        if (_failure is not null)
        {
            throw _failure;
        }
    }
}

internal static class CopilotSessionServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Copilot session journal and retention options, and decorates the registered <see cref="IAgentFactory"/>
    /// so job attempts journal their sessions. Call after the agent factory is registered.
    /// </summary>
    internal static IServiceCollection AddTayOsCopilotSessions(this IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(CopilotSessionJournal)))
        {
            return services;
        }

        services.AddOptions<CopilotSessionOptions>()
            .BindConfiguration("CopilotSessions")
            .Validate(options => options.Retention > TimeSpan.Zero, "CopilotSessions:Retention must be positive.")
            .ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<CopilotSessionJournal>();
        services.TryAddSingleton<IJobExecutionJournal>(provider => provider.GetRequiredService<CopilotSessionJournal>());

        var descriptor = services.LastOrDefault(d => d.ServiceType == typeof(IAgentFactory) && !d.IsKeyedService)
            ?? throw new InvalidOperationException("Register an IAgentFactory before Copilot session recording.");
        if (descriptor.Lifetime != ServiceLifetime.Singleton)
        {
            throw new InvalidOperationException("Copilot session recording requires a singleton IAgentFactory.");
        }

        services.Remove(descriptor);
        services.AddSingleton<IAgentFactory>(provider => descriptor switch
        {
            { ImplementationInstance: IAgentFactory instance } => new CopilotSessionRecordingAgentFactory(instance, ownsInner: false),
            { ImplementationFactory: { } factory } => new CopilotSessionRecordingAgentFactory((IAgentFactory)factory(provider), ownsInner: true),
            _ => new CopilotSessionRecordingAgentFactory(
                (IAgentFactory)ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType!), ownsInner: true)
        });
        return services;
    }
}
