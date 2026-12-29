using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using TayOs.Data;

namespace TayOs.Agents;

internal sealed record AgentSourceApproval(AgentRunToolSelection Selection, AgentSourceRevision Revision);
internal sealed record AgentRunAuthorization(Guid OwnerId, AgentSourceApproval[] Sources)
{
    internal bool Matches(AgentRunToolSelection[] selections) => OwnerId != Guid.Empty
        && Sources is not null && Sources.Select(source => source?.Selection).SequenceEqual(selections);
}

internal sealed class AgentRunToolBindings(ITayOsUser user, IServiceProvider services, IAgentSourceAccess access,
    ITransientFailureDetector failures)
{
    internal sealed record Binding(AgentToolRegistration Tool, AgentSourceApproval Approval, AgentToolResource Resource,
        AgentToolScopeProvider Scope);

    internal ITayOsUser User => user;

    public IReadOnlyList<AgentToolRegistration> Catalog() =>
        services.GetKeyedServices<AgentToolRegistration>(KeyedService.AnyKey).OrderBy(tool => tool.Id, StringComparer.Ordinal).ToArray();

    /// <summary>The tool's display label: its scope's tool label, else the definition's unavailable label, else its ID.</summary>
    public string Label(BuiltInAgentTool requirement, Binding? binding)
    {
        var scope = binding?.Scope ?? (services.GetKeyedServices<AgentToolRegistration>(requirement.Id).Take(2).ToArray() is [var tool]
            ? UserAgents.Of(user).Scope(tool.ResourceType) : null);
        return scope?.ToolLabel ?? requirement.UnavailableLabel ?? requirement.Id;
    }

    public AgentRunToolSession OpenSession(AgentRunAuthorization authorization, Action requireInference, CancellationToken ct,
        TimeZoneInfo? timeZone = null) => new(services, this, authorization, requireInference, ct, failures, timeZone);

    public async Task ValidateSelectionAsync(AgentRunToolSelection selection, CancellationToken ct) =>
        _ = await BindAsync(user.Id, selection, ct);

    public async Task<AgentRunAuthorization> AuthorizeAsync(AgentRunToolSelection[] selections, CancellationToken ct)
    {
        var owner = user.Id;
        if (owner == Guid.Empty)
        {
            throw AccessChanged();
        }
        var bindings = new List<AgentSourceApproval>(selections.Length);
        foreach (var selection in selections)
        {
            bindings.Add((await BindAsync(owner, selection, ct)).Approval);
        }
        return new(owner, [.. bindings]);
    }

    public async Task<Binding[]> BindApprovedAsync(AgentRunAuthorization authorization, CancellationToken ct)
    {
        var bindings = new List<Binding>(authorization.Sources.Length);
        foreach (var approval in authorization.Sources)
        {
            bindings.Add(await BindApprovedAsync(authorization.OwnerId, approval, ct));
        }
        return [.. bindings];
    }

    public async Task<Binding> BindApprovedAsync(Guid owner, AgentSourceApproval approval, CancellationToken ct)
    {
        var binding = await BindAsync(owner, approval.Selection, ct);
        return binding.Approval == approval ? binding : throw AccessChanged();
    }

    private async Task<Binding> BindAsync(Guid owner, AgentRunToolSelection selection, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (owner != user.Id || owner == Guid.Empty)
        {
            throw AccessChanged();
        }
        var matches = services.GetKeyedServices<AgentToolRegistration>(selection.Id).Take(2).ToArray();
        if (matches is not [var tool] || (selection.AllowImages && tool.ImageOptIn is null))
        {
            throw ToolUnavailable();
        }

        if (UserAgents.Of(user).Scope(tool.ResourceType) is not { } scope)
        {
            throw AccessChanged();
        }

        AgentToolResourceGrant<AgentToolResource>? grant;
        try
        {
            grant = await access.ReadRevisionAsync(scope, user, selection.Target, ct).WaitAsync(ct);
        }
        catch (Exception exception) when (selection.Target is AgentNamedTarget && !ct.IsCancellationRequested && !failures.IsTransient(exception))
        {
            throw new JobFailedException("agent_target_unavailable", "A selected tool could not check access to its source.");
        }
        return grant is not null
            ? new(tool, new(selection, new(grant.Revision, grant.SelectionRevision)), grant.Resource, scope) : throw AccessChanged();
    }

    internal static JobFailedException AccessChanged() => new("agent_target_access",
        "The agent no longer has access to a selected source. Check the source and its permissions, then start a new run.");

    internal static JobFailedException ToolUnavailable() => new("agent_tool_not_configured",
        "A selected tool is missing or registered more than once. Check the agent's configured tools.");

    internal static JobFailedException NotAuthorized() => new("agent_run_not_authorized",
        "This run's source approval is missing or doesn't match the agent. Start a new run.");
}

internal sealed class AgentRunToolSession(IServiceProvider services, AgentRunToolBindings bindings,
    AgentRunAuthorization authorization, Action requireInference, CancellationToken runToken, ITransientFailureDetector failures,
    TimeZoneInfo? timeZone = null)
{
    internal const int MaxResultBytes = 16 * 1024;

    /// <summary>The most images one run sends, each at most <see cref="AgentToolImage.MaxBytes"/>.</summary>
    internal const int MaxImages = 4;
    private const int MaxArgumentsBytes = 4 * 1024;
    private const int MaxCalls = 24;
    private readonly SemaphoreSlim _serial = new(1);
    private readonly HashSet<AgentRunTarget> _readTargets = [];
    private readonly List<AgentRunSource> _imageSources = [];
    private volatile bool _closed;
    private int _calls;
    private JobFailureException? _failure;

    private JobFailureException? Failure => Volatile.Read(ref _failure);

    public AIFunction Create(AgentRunToolBindings.Binding binding) => new ReadFunction(this, binding);

    // Read only after CloseAsync has drained tool calls.
    public bool WasRead(AgentRunTarget target) => _readTargets.Contains(target);

    /// <summary>The citations of the images sent to the model. Read only after CloseAsync has drained tool calls.</summary>
    public IReadOnlyList<AgentRunSource> ImageSources => _imageSources;

    public async Task CloseAsync(CancellationToken ct)
    {
        _closed = true;
        await _serial.WaitAsync(ct);
        _serial.Release();
        if (Failure is { } failure)
        {
            throw failure;
        }
    }

    internal async ValueTask<AgentReadItem[]> ReadBriefingAsync(AgentRunToolBindings.Binding selected, CancellationToken ct) =>
        await ReadCheckedAsync(selected, async token =>
        {
            var items = await selected.Tool.ReadBriefingAsync(services, bindings.User, selected.Resource, token, timeZone)
                .WaitAsync(token);
            if (items is null || items.Any(item => item?.Excerpt is null))
            {
                throw new AgentToolContractException("A briefing source returned invalid excerpts.");
            }
            var excerpts = new AgentExcerpts([.. items.Select(item => item.Excerpt)]);
            if (!AgentExcerpts.Valid(excerpts))
            {
                throw new AgentToolContractException("A briefing source returned invalid excerpts.");
            }
            CheckSize(JsonSerializer.SerializeToElement(excerpts));
            return items;
        }, ct);

    private async ValueTask<object?> ReadAsync(AgentRunToolBindings.Binding selected, AIFunctionArguments arguments, CancellationToken ct)
    {
        var sent = await ReadCheckedAsync(selected, async token =>
        {
            var input = JsonSerializer.SerializeToElement<IDictionary<string, object?>>(arguments);
            if (Encoding.UTF8.GetByteCount(input.GetRawText()) > MaxArgumentsBytes)
            {
                throw new JobFailedException("agent_tool_contract", "The agent supplied too much tool input.");
            }
            if (!selected.Approval.Selection.AllowImages)
            {
                var result = await selected.Tool.ReadAsync(services, bindings.User, selected.Resource, input, token, timeZone)
                    .WaitAsync(token);
                CheckSize(result);
                return (object?)result;
            }

            if (_imageSources.Count >= MaxImages)
            {
                throw new JobFailedException("agent_tool_limit", "The agent exceeded its image budget.");
            }
            var read = await selected.Tool.ReadWithImageAsync(services, bindings.User, selected.Resource, input, token, timeZone)
                .WaitAsync(token);
            CheckSize(read.Result);
            if (read.Image is not { } image)
            {
                return read.Result;
            }
            if (!AgentToolImage.Valid(image))
            {
                throw new AgentToolContractException("A tool returned an image that did not pass validation.");
            }
            return new AgentToolImageReply(read.Result, image);
        }, ct, accepted => { if (accepted is AgentToolImageReply reply) _imageSources.Add(new(reply.Image.Citation, reply.Image.Link)); });

        // Copilot sends the text as the tool's result and the image as an inline image result for the model.
        return sent is AgentToolImageReply image
            ? (AIContent[])[new TextContent(image.Result.GetRawText()), new TextContent(ImageCitation(image.Image)),
                new DataContent(image.Image.Bytes, image.Image.MediaType)]
            : sent;
    }

    private sealed record AgentToolImageReply(JsonElement Result, AgentToolImage Image);

    internal static string ImageCitation(AgentToolImage image) => $"Image citation: {image.Citation}";

    private static void CheckSize(JsonElement result)
    {
        if (Encoding.UTF8.GetByteCount(result.GetRawText()) > MaxResultBytes)
        {
            throw new JobFailedException("agent_tool_limit", "A selected tool returned too much data.");
        }
    }

    private async ValueTask<TResult> ReadCheckedAsync<TResult>(AgentRunToolBindings.Binding selected,
        Func<CancellationToken, Task<TResult>> read, CancellationToken ct, Action<TResult>? accepted = null)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, runToken);
        var token = linked.Token;
        await _serial.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            if (Failure is { } previous) throw previous;
            if (_closed || ++_calls > MaxCalls)
            {
                throw new JobFailedException("agent_tool_limit", "The agent exceeded its read-tool budget.");
            }

            await RecheckAsync();
            var result = await read(token);
            // Owner, source, grant and revision are checked again before anything, including an image, reaches the model.
            await RecheckAsync();
            token.ThrowIfCancellationRequested();
            _readTargets.Add(selected.Approval.Selection.Target);
            accepted?.Invoke(result);
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Tool/SDK boundaries must not echo an exception containing input, provider data or a tool payload.
            JobFailureException failure = exception switch
            {
                TransientJobException { ErrorCode: "agent_run_database" } => AgentRunJobHandler.AccessUnavailable(),
                _ when failures.IsTransient(exception) => AgentRunJobHandler.AccessUnavailable(),
                AgentToolAccessException or JobFailedException { ErrorCode: "agent_target_access" } => AgentRunToolBindings.AccessChanged(),
                JobFailedException { ErrorCode: "agent_run_not_authorized" } => AgentRunToolBindings.NotAuthorized(),
                JobFailedException { ErrorCode: "agent_inference_disabled" } => AgentRunJobHandler.InferenceDisabled(),
                JobFailedException { ErrorCode: "agent_target_unavailable" } => new JobFailedException("agent_target_unavailable",
                    "A selected tool could not check access to its source."),
                JobFailedException { ErrorCode: "agent_tool_limit" } => new JobFailedException("agent_tool_limit",
                    "An agent read exceeded its call or result limit."),
                AgentToolContractException or JsonException or JobFailedException { ErrorCode: "agent_tool_contract" } =>
                    new JobFailedException("agent_tool_contract", "A tool's input or result did not pass validation."),
                _ => new JobFailedException("agent_tool_read", "A selected tool could not read its source.")
            };
            Interlocked.CompareExchange(ref _failure, failure, null);
            throw failure;
        }
        finally
        {
            _serial.Release();
        }

        async Task RecheckAsync()
        {
            requireInference();
            var current = await bindings.BindApprovedAsync(authorization.OwnerId, selected.Approval, token);
            if (current.Resource != selected.Resource)
            {
                throw AgentRunToolBindings.AccessChanged();
            }
            requireInference();
        }
    }

    private sealed class ReadFunction(AgentRunToolSession session, AgentRunToolBindings.Binding binding) : AIFunction
    {
        // The transport name encodes namespaced IDs injectively and uses only Copilot-compatible characters.
        public override string Name => binding.Tool.Id.Replace('.', '_');
        public override string Description => binding.Tool.Description;
        public override JsonElement JsonSchema => binding.Tool.ArgumentSchema;
        public override JsonElement? ReturnJsonSchema => binding.Tool.ResultSchema;
        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken) =>
            session.ReadAsync(binding, arguments, cancellationToken);
    }
}
