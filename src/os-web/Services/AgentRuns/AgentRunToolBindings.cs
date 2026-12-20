using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using TayOs.Data;

namespace TayOs.Services.AgentRuns;

internal sealed record AgentSourceApproval(AgentRunToolSelection Selection, AgentSourceRevision Revision);
internal sealed record AgentRunAuthorization(Guid OwnerId, Guid InferenceRevision, AgentSourceApproval[] Sources)
{
    internal bool Matches(AgentRunToolSelection[] selections) => OwnerId != Guid.Empty && InferenceRevision != Guid.Empty
        && Sources is not null && Sources.Select(source => source?.Selection).SequenceEqual(selections);
}

internal sealed class AgentRunToolBindings(IServiceProvider services, ICurrentUser user, IAgentSourceAccess access,
    IAgentInferenceConsent consent)
{
    internal sealed record Binding(AgentToolRegistration Tool, AgentSourceApproval Approval, AgentToolResource Resource);

    public IReadOnlyList<AgentToolRegistration> Catalog() =>
        services.GetKeyedServices<AgentToolRegistration>(KeyedService.AnyKey).OrderBy(tool => tool.Id, StringComparer.Ordinal).ToArray();

    public AgentRunToolSession OpenSession(AgentRunAuthorization authorization, Action requireInference, CancellationToken ct) =>
        new(services, this, authorization, requireInference, ct);

    public async Task ValidateSelectionAsync(AgentRunToolSelection selection, CancellationToken ct) =>
        _ = await BindAsync(user.User.Id, selection, ct);

    public async Task<AgentRunAuthorization> AuthorizeAsync(AgentRunToolSelection[] selections, CancellationToken ct)
    {
        var owner = user.User.Id;
        var revision = await consent.ReadAsync(ct).WaitAsync(ct);
        if (owner == Guid.Empty || revision is null || revision == Guid.Empty)
        {
            throw ConsentChanged();
        }
        var bindings = new List<AgentSourceApproval>(selections.Length);
        foreach (var selection in selections)
        {
            bindings.Add((await BindAsync(owner, selection, ct)).Approval);
        }
        await RequireConsentAsync(owner, revision.Value, ct);
        return new(owner, revision.Value, [.. bindings]);
    }

    public async Task<Binding[]> BindApprovedAsync(AgentRunAuthorization authorization, CancellationToken ct)
    {
        await RequireConsentAsync(authorization.OwnerId, authorization.InferenceRevision, ct);
        var bindings = new List<Binding>(authorization.Sources.Length);
        foreach (var approval in authorization.Sources)
        {
            bindings.Add(await BindApprovedAsync(authorization.OwnerId, approval, ct));
        }
        await RequireConsentAsync(authorization.OwnerId, authorization.InferenceRevision, ct);
        return [.. bindings];
    }

    public async Task<Binding> BindApprovedAsync(Guid owner, AgentSourceApproval approval, CancellationToken ct)
    {
        var binding = await BindAsync(owner, approval.Selection, ct);
        return binding.Approval == approval ? binding : throw AccessChanged();
    }

    public async Task RequireConsentAsync(Guid owner, Guid revision, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (owner == Guid.Empty || user.User.Id != owner || revision == Guid.Empty
            || await consent.ReadAsync(ct).WaitAsync(ct) != revision)
        {
            throw ConsentChanged();
        }
    }

    private async Task<Binding> BindAsync(Guid owner, AgentRunToolSelection selection, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (owner != user.User.Id || owner == Guid.Empty)
        {
            throw AccessChanged();
        }
        var matches = services.GetKeyedServices<AgentToolRegistration>(selection.Id).Take(2).ToArray();
        if (matches is not [var tool])
        {
            throw new JobFailedException("agent_tool_not_configured",
                "A selected tool is missing or registered more than once. Check the agent's configured tools.");
        }

        AgentToolResource? resource = selection.Target switch
        {
            AgentOwnerTarget => new AgentOwnerResource(),
            AgentAccountTarget account => new AgentAccountResource(account.Alias),
            AgentCalendarTarget calendar => new AgentCalendarResource(calendar.AccountAlias, calendar.CalendarId),
            AgentFeedTarget feed => new AgentFeedResource(feed.FeedId),
            _ => null
        };
        if (selection.Target is AgentNamedTarget named && tool.HasNamedScope)
        {
            var grant = await ResolveNamedAsync(tool, owner, named.Key, ct);
            return grant is not null && grant.Resource.GetType() == tool.ResourceType
                ? new(tool, new(selection, new(grant.Revision)), grant.Resource) : throw AccessChanged();
        }
        if (resource is null || resource.GetType() != tool.ResourceType
            || await access.ReadRevisionAsync(selection.Target, ct).WaitAsync(ct) is not { } revision)
        {
            throw AccessChanged();
        }
        return new(tool, new(selection, revision), resource);
    }

    private async Task<AgentToolResourceGrant<AgentToolResource>?> ResolveNamedAsync(AgentToolRegistration tool,
        Guid owner, string key, CancellationToken ct)
    {
        try
        {
            return await tool.ResolveNamedScopeAsync(services, owner, key, ct).WaitAsync(ct);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested && !TransientDatabaseFailure.IsTransient(exception))
        {
            throw new JobFailedException("agent_target_unavailable", "A selected tool could not check access to its source.");
        }
    }

    internal static JobFailedException AccessChanged() => new("agent_target_access",
        "The agent no longer has access to a selected source. Check the source and its permissions, then start a new run.");

    internal static JobFailedException ConsentChanged() => new("agent_inference_not_authorized",
        "Hosted inference approval is missing or has changed. Check your agent data settings and start a new run.");
}

internal sealed class AgentRunToolSession(IServiceProvider services, AgentRunToolBindings bindings,
    AgentRunAuthorization authorization, Action requireInference, CancellationToken runToken)
{
    internal const int MaxResultBytes = 16 * 1024;
    private const int MaxArgumentsBytes = 4 * 1024;
    private const int MaxCalls = 24;
    private readonly SemaphoreSlim _serial = new(1);
    private readonly HashSet<AgentRunTarget> _readTargets = [];
    private volatile bool _closed;
    private int _calls;
    private JobFailureException? _failure;

    private JobFailureException? Failure => Volatile.Read(ref _failure);

    public AIFunction Create(AgentRunToolBindings.Binding binding) => new ReadFunction(this, binding);

    // Read only after CloseAsync has drained tool calls.
    public bool WasRead(AgentRunTarget target) => _readTargets.Contains(target);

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
            RecentItemsArguments args = new();
            var items = (selected.Tool.Id, selected.Resource) switch
            {
                (AgentReadToolRegistration.Mail, AgentAccountResource mail) =>
                    await services.GetRequiredService<ReadAgentMail>().ReadItemsAsync(mail, args, true, token).WaitAsync(token),
                (AgentReadToolRegistration.News, AgentFeedResource feed) =>
                    await services.GetRequiredService<ReadAgentNews>().ReadItemsAsync(feed, args, token).WaitAsync(token),
                (AgentReadToolRegistration.Calendar, AgentCalendarResource calendar) =>
                    await services.GetRequiredService<ReadAgentCalendar>().ReadItemsAsync(calendar, args, token).WaitAsync(token),
                _ => throw AgentRunToolBindings.AccessChanged()
            };
            var excerpts = new AgentExcerpts([.. items.Select(item => item.Excerpt)]);
            if (!AgentExcerpts.Valid(excerpts))
            {
                throw new AgentToolContractException("A briefing source returned invalid excerpts.");
            }
            CheckSize(JsonSerializer.SerializeToElement(excerpts));
            return items;
        }, ct);

    private async ValueTask<object?> ReadAsync(AgentRunToolBindings.Binding selected, AIFunctionArguments arguments, CancellationToken ct) =>
        await ReadCheckedAsync(selected, async token =>
        {
            var input = JsonSerializer.SerializeToElement<IDictionary<string, object?>>(arguments);
            if (Encoding.UTF8.GetByteCount(input.GetRawText()) > MaxArgumentsBytes)
            {
                throw new JobFailedException("agent_tool_contract", "The agent supplied too much tool input.");
            }
            var result = await selected.Tool.ReadAsync(services, authorization.OwnerId, selected.Resource, input, token).WaitAsync(token);
            CheckSize(result);
            return result;
        }, ct);

    private static void CheckSize(JsonElement result)
    {
        if (Encoding.UTF8.GetByteCount(result.GetRawText()) > MaxResultBytes)
        {
            throw new JobFailedException("agent_tool_limit", "A selected tool returned too much data.");
        }
    }

    private async ValueTask<TResult> ReadCheckedAsync<TResult>(AgentRunToolBindings.Binding selected,
        Func<CancellationToken, Task<TResult>> read, CancellationToken ct)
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
            await RecheckAsync();
            token.ThrowIfCancellationRequested();
            _readTargets.Add(selected.Approval.Selection.Target);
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
                _ when TransientDatabaseFailure.IsTransient(exception) => AgentRunJobHandler.AccessUnavailable(),
                JobFailedException { ErrorCode: "agent_target_access" } => AgentRunToolBindings.AccessChanged(),
                JobFailedException { ErrorCode: "agent_inference_not_authorized" } => AgentRunToolBindings.ConsentChanged(),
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
            await bindings.RequireConsentAsync(authorization.OwnerId, authorization.InferenceRevision, token);
            var current = await bindings.BindApprovedAsync(authorization.OwnerId, selected.Approval, token);
            if (current.Resource != selected.Resource)
            {
                throw AgentRunToolBindings.AccessChanged();
            }
            await bindings.RequireConsentAsync(authorization.OwnerId, authorization.InferenceRevision, token);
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
