using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using TayOs.Data;

namespace TayOs.Agents;

internal sealed record AgentSourceApproval(AgentRunToolSelection Selection, AgentSourceRevision Revision);
internal sealed record AgentNodeApproval(string Path, AgentSourceApproval[] Sources);

internal sealed record AgentRunAuthorization(Guid OwnerId, [property: JsonRequired] AgentNodeApproval[] Nodes)
{
    internal bool Matches(AgentDefinitionSnapshot definition) => MatchingNodes(definition) is not null;

    internal AgentNodeApproval[]? MatchingNodes(AgentDefinitionSnapshot definition)
    {
        if (OwnerId == Guid.Empty || Nodes is null)
        {
            return null;
        }
        var i = 0;
        foreach (var (path, node) in definition.Nodes())
        {
            if (i == Nodes.Length || Nodes[i++] is not { Sources: { } sources } approval || approval.Path != path
                || !sources.Select(source => source?.Selection).SequenceEqual(node.Tools))
            {
                return null;
            }
        }
        return i == Nodes.Length ? Nodes : null;
    }
}

internal sealed class AgentRunToolBindings(ITayOsUser user, IServiceProvider services, IAgentSourceAccess access,
    ITransientFailureDetector failures)
{
    internal sealed record Binding(AgentToolRegistration Tool, AgentSourceApproval Approval, AgentToolResource Resource,
        AgentToolScopeProvider Scope);

    internal sealed record BoundNode(string Path, Guid OwnerId, Binding[] Tools);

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

    public AgentRunToolSession OpenSession(BoundNode node, Action requireInference, CancellationToken ct,
        TimeZoneInfo? timeZone = null) =>
        new(new Lazy<IAgentToolHandlerResolver>(services.GetRequiredService<IAgentToolHandlerResolver>),
            this, node, requireInference, ct, failures, timeZone);

    public async Task ValidateSelectionAsync(AgentRunToolSelection selection, CancellationToken ct) =>
        _ = await BindAsync(user.Id, selection, ct);

    public async Task<AgentRunAuthorization> AuthorizeAsync(AgentDefinitionSnapshot definition, CancellationToken ct)
    {
        var owner = user.Id;
        if (owner == Guid.Empty)
        {
            throw AccessChanged();
        }
        var approvals = new List<AgentNodeApproval>();
        foreach (var (path, node) in definition.Nodes())
        {
            ct.ThrowIfCancellationRequested();
            var sources = new List<AgentSourceApproval>(node.Tools.Length);
            foreach (var selection in node.Tools)
            {
                sources.Add((await BindAsync(owner, selection, ct)).Approval);
            }
            approvals.Add(new(path, [.. sources]));
        }
        return new(owner, [.. approvals]);
    }

    public async Task<BoundNode[]> BindApprovedAsync(AgentDefinitionSnapshot definition, AgentRunAuthorization authorization,
        CancellationToken ct)
    {
        if (authorization.OwnerId != user.Id)
        {
            throw AccessChanged();
        }
        var approvals = authorization.MatchingNodes(definition) ?? throw NotAuthorized();
        var nodes = new List<BoundNode>(approvals.Length);
        foreach (var node in approvals)
        {
            ct.ThrowIfCancellationRequested();
            var tools = new List<Binding>(node.Sources.Length);
            try
            {
                foreach (var approval in node.Sources)
                {
                    tools.Add(await BindApprovedAsync(authorization.OwnerId, approval, ct, node.Path));
                }
            }
            catch (JobFailedException exception) when (node.Path != AgentSubagents.RootPath)
            {
                throw AgentRunTurns.NodeFailure(node.Path, exception);
            }
            catch (Exception exception) when (node.Path != AgentSubagents.RootPath && failures.IsTransient(exception))
            {
                throw AgentRunTurns.NodeFailure(node.Path, AgentRunJobHandler.AccessUnavailable());
            }
            nodes.Add(new(node.Path, authorization.OwnerId, [.. tools]));
        }
        return [.. nodes];
    }

    internal async Task RecheckAsync(BoundNode node, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (node.OwnerId != user.Id || node.OwnerId == Guid.Empty)
        {
            throw AccessChanged();
        }
        foreach (var tool in node.Tools)
        {
            await RecheckAsync(node.OwnerId, tool, ct, node.Path);
        }
    }

    internal async Task RecheckAsync(Guid owner, Binding expected, CancellationToken ct, string? path = null)
    {
        if (await BindApprovedAsync(owner, expected.Approval, ct, path) != expected)
        {
            throw AccessChanged(expected.Scope, path);
        }
    }

    private async Task<Binding> BindApprovedAsync(Guid owner, AgentSourceApproval approval, CancellationToken ct, string? path)
    {
        var binding = await BindAsync(owner, approval.Selection, ct, path);
        return binding.Approval == approval ? binding : throw AccessChanged(binding.Scope, path);
    }

    private async Task<Binding> BindAsync(Guid owner, AgentRunToolSelection selection, CancellationToken ct, string? path = null)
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
            ? new(tool, new(selection, new(grant.Revision, grant.SelectionRevision)), grant.Resource, scope)
            : throw AccessChanged(scope, path);
    }

    internal static JobFailedException AccessChanged(AgentToolScopeProvider? scope = null, string? path = null)
    {
        if (scope?.AccessChangedGuidance is not { } guidance)
        {
            return new("agent_target_access",
                "The agent no longer has access to a selected source. Check the source and its permissions, then start a new run.");
        }
        return path is null or AgentSubagents.RootPath
            ? new("agent_target_access", $"The agent no longer has access to a selected source. {guidance}")
            : new("agent_subagent_access", $"{AgentRunTurns.SubagentErrorLabel(path)} could not access a selected source. {guidance}");
    }

    internal static JobFailedException ToolUnavailable() => new("agent_tool_not_configured",
        "A selected tool is missing or registered more than once. Check the agent's configured tools.");

    internal static JobFailedException NotAuthorized() => new("agent_run_not_authorized",
        "This run's source approval is missing or doesn't match the agent. Start a new run.");
}

internal sealed class AgentRunToolSession(Lazy<IAgentToolHandlerResolver> handlers, AgentRunToolBindings bindings,
    AgentRunToolBindings.BoundNode node, Action requireInference, CancellationToken runToken, ITransientFailureDetector failures,
    TimeZoneInfo? timeZone = null)
{
    internal const int MaxResultBytes = 16 * 1024;

    /// <summary>The most images one run sends, each at most <see cref="AgentToolImage.MaxBytes"/>.</summary>
    internal const int MaxImages = 4;
    private const int MaxArgumentsBytes = 4 * 1024;
    private const int MaxCalls = 24;
    private readonly SemaphoreSlim _serial = new(1);
    private readonly HashSet<AgentRunToolBindings.Binding> _readBindings = [];
    private readonly List<SourceAttribution> _imageSources = [];
    private volatile bool _closed;
    private int _calls;
    private int _sourcesRead;
    private JobFailureException? _failure;

    private JobFailureException? Failure => Volatile.Read(ref _failure);

    public AIFunction Create(AgentRunToolBindings.Binding binding) => new ReadFunction(this, binding);

    // Read only after CloseAsync has drained tool calls.
    public bool WasRead(AgentRunToolBindings.Binding binding) => _readBindings.Contains(binding);
    public int Calls => Volatile.Read(ref _calls);
    public int SourcesRead => Volatile.Read(ref _sourcesRead);
    public Func<CancellationToken, Task>? OnSourceRead { get; set; }

    /// <summary>The citations of the images sent to the model. Read only after CloseAsync has drained tool calls.</summary>
    public IReadOnlyList<SourceAttribution> ImageSources => _imageSources;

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
            var items = await selected.Tool.ReadBriefingAsync(handlers.Value, bindings.User, selected.Resource, token, timeZone)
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
                var result = await selected.Tool.ReadAsync(handlers.Value, bindings.User, selected.Resource, input, token, timeZone)
                    .WaitAsync(token);
                CheckSize(result);
                return (object?)result;
            }

            if (_imageSources.Count >= MaxImages)
            {
                throw new JobFailedException("agent_tool_limit", "The agent exceeded its image budget.");
            }
            var read = await selected.Tool.ReadWithImageAsync(handlers.Value, bindings.User, selected.Resource, input, token, timeZone)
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
        var reporting = false;
        try
        {
            token.ThrowIfCancellationRequested();
            if (Failure is { } previous) throw previous;
            if (!node.Tools.Contains(selected))
            {
                throw AgentRunToolBindings.NotAuthorized();
            }
            if (_closed || ++_calls > MaxCalls)
            {
                throw new JobFailedException("agent_tool_limit", "The agent exceeded its read-tool budget.");
            }

            await RecheckAsync();
            var result = await read(token);
            // Owner, source, grant and revision are checked again before anything, including an image, reaches the model.
            await RecheckAsync();
            token.ThrowIfCancellationRequested();
            var newSource = _readBindings.Add(selected);
            if (newSource)
            {
                Volatile.Write(ref _sourcesRead, _readBindings.Count);
            }
            accepted?.Invoke(result);
            if (newSource && OnSourceRead is { } report)
            {
                reporting = true;
                await report(token);
                reporting = false;
                await RecheckAsync();
                token.ThrowIfCancellationRequested();
            }
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (!reporting)
        {
            // Tool/SDK boundaries must not echo an exception containing input, provider data or a tool payload.
            JobFailureException failure = exception switch
            {
                TransientJobException { ErrorCode: "agent_run_database" } => AgentRunJobHandler.AccessUnavailable(),
                _ when failures.IsTransient(exception) => AgentRunJobHandler.AccessUnavailable(),
                AgentToolAccessException or JobFailedException { ErrorCode: "agent_target_access" } =>
                    AgentRunToolBindings.AccessChanged(selected.Scope, node.Path),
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
            await bindings.RecheckAsync(node.OwnerId, selected, token);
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
