using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Agents;

internal enum AgentRunTrigger
{
    Manual = 1,
    Cron,
    EntryPoint
}

[JsonDerivedType(typeof(AgentAccountTarget), "account")]
[JsonDerivedType(typeof(AgentCalendarTarget), "calendar")]
[JsonDerivedType(typeof(AgentFeedTarget), "feed")]
[JsonDerivedType(typeof(AgentOwnerTarget), "owner")]
[JsonDerivedType(typeof(AgentNamedTarget), "named")]
internal abstract record AgentRunTarget;

internal sealed record AgentOwnerTarget : AgentRunTarget;
internal sealed record AgentAccountTarget(string Alias) : AgentRunTarget;
internal sealed record AgentCalendarTarget(string AccountAlias, string CalendarId) : AgentRunTarget;
internal sealed record AgentFeedTarget(Guid FeedId) : AgentRunTarget;
internal sealed record AgentNamedTarget(string Key) : AgentRunTarget;

internal sealed record AgentRunToolSelection(string Id, AgentRunTarget Target)
{
    /// <summary>
    /// The owner's per-agent opt-in to images from this tool. It's part of the approved selection, so turning it on needs
    /// a new approval. Omitted when false so existing snapshots and approvals keep matching.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllowImages { get; init; }
}

internal sealed record AgentDefinitionSnapshot(string Id, string Revision, string Instructions, AgentRunToolSelection[] Tools)
{
    public string? BuiltInTitle { get; init; }
    public string? BuiltInFingerprint { get; init; }
    public string? PrivateTitle { get; init; }
    public AgentSubagentSnapshot[] Subagents { get; init; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CardOutput { get; init; }

    internal bool MatchesNode(AgentDefinitionSnapshot other) =>
        this with { Tools = other.Tools, Subagents = other.Subagents } == other && Tools.SequenceEqual(other.Tools);

    internal bool MatchesTree(AgentDefinitionSnapshot other) =>
        MatchesNode(other) && Subagents.Length == other.Subagents.Length
        && Subagents.Zip(other.Subagents).All(pair => pair.First.FunctionName == pair.Second.FunctionName
            && pair.First.Description == pair.Second.Description && pair.First.Definition.MatchesTree(pair.Second.Definition));
}

/// <summary>The schedule revision and due instant a cron run was dispatched for.</summary>
internal sealed record AgentScheduleSlot(Guid ScheduleId, int Revision, DateTimeOffset DueUtc)
{
    public string? TimeZoneId { get; init; }
}

internal sealed record AgentRunInput(Guid SnapshotId, AgentDefinitionSnapshot Definition, AgentRunTrigger Trigger,
    bool HostedInferenceApproved, AgentRunAuthorization? Authorization = null)
{
    public AgentScheduleSlot? Schedule { get; init; }

    internal AgentRunPayload ToPayload() => new(SnapshotId, Definition.Subagents.Length > 0);

    internal bool IsValid => SnapshotId != Guid.Empty && Enum.IsDefined(Trigger)
        && (Schedule is null || (Trigger == AgentRunTrigger.Cron && Schedule.ScheduleId != Guid.Empty && Schedule.Revision > 0))
        && IsValidTree(Definition);

    private static bool IsValidTree(AgentDefinitionSnapshot root)
    {
        var path = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        return Visit(root, 0);

        bool Visit(AgentDefinitionSnapshot? node, int depth)
        {
            if (node is null || !IsReference(node.Id, 128) || !IsReference(node.Revision, 128)
                || string.IsNullOrWhiteSpace(node.Instructions) || node.Instructions.Length > 16_000
                || node.Subagents is not { Length: <= AgentSubagents.MaxDirect }
                || node.Tools is not { Length: <= 16 } || node.Tools.Any(selection => selection is null
                    || !IsReference(selection.Id, 128) || !IsValidTarget(selection.Target))
                || node.Tools.Select(selection => selection.Id).Distinct(StringComparer.Ordinal).Count() != node.Tools.Length)
            {
                return false;
            }
            var isPrivate = node.Id.StartsWith(SavedPrivateAgent.IdPrefix, StringComparison.Ordinal);
            if (isPrivate ? !IsReference(node.PrivateTitle, 160) || node.BuiltInTitle is not null
                    || !AgentSubagents.TryParsePrivatePin(node.Id, node.Revision, out _)
                : node.PrivateTitle is not null || node.Subagents.Length != 0
                    || (node.BuiltInTitle is null ? depth != 0 : !IsReference(node.BuiltInTitle, 160)))
            {
                return false;
            }
            if (node.BuiltInTitle is null ? node.BuiltInFingerprint is not null
                : node.BuiltInFingerprint is not { Length: 64 } || !node.BuiltInFingerprint.All(char.IsAsciiHexDigit))
            {
                return false;
            }
            if (node.Subagents.Length == 0)
            {
                return !path.Contains(node.Id);
            }
            if (depth >= AgentSubagents.MaxDepth || !path.Add(node.Id))
            {
                return false;
            }
            var names = AgentSubagents.FunctionNames(node.Tools);
            foreach (var child in node.Subagents)
            {
                if (child is null || ++count > AgentSubagents.MaxTotal
                    || AgentSubagents.CheckLink(child.FunctionName, child.Description, names) is not null
                    || !Visit(child.Definition, depth + 1))
                {
                    return false;
                }
            }
            path.Remove(node.Id);
            return true;
        }
    }

    internal static bool IsValidTarget(AgentRunTarget? target) => target switch
    {
        AgentAccountTarget account => IsReference(account.Alias, 64),
        AgentCalendarTarget calendar => IsReference(calendar.AccountAlias, 64) && IsReference(calendar.CalendarId, 512),
        AgentFeedTarget feed => feed.FeedId != Guid.Empty,
        AgentOwnerTarget => true,
        AgentNamedTarget named => IsReference(named.Key, 512),
        _ => false
    };

    internal static bool IsReference(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && !value.Any(char.IsControl);
}

internal sealed record AgentRunPayload(Guid SnapshotId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool HasSubagents = false);

internal sealed record AgentRunState(Guid Id, string DefinitionId, string Revision, AgentRunTrigger Trigger,
    WorkItemStatus Status, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt, string Message, string? Error);

/// <summary>One owner-scoped start path for all triggers. Callers must obtain explicit hosted inference authorization.</summary>
internal sealed class AgentRunService(IAgentOrchestratorService jobs, IAgentRunStore store, AgentRunToolBindings tools,
    AgentWorkflows workflows)
{
    public async Task<Guid> StartAsync(string requestId, AgentDefinitionSnapshot definition, AgentRunTrigger trigger,
        bool allowHostedInference, CancellationToken ct, AgentRunAuthorization? authorization = null)
        => Guid.Parse((await QueueAsync(requestId, definition, trigger, allowHostedInference, ct, authorization)).Id);

    internal async Task<WorkItemProgress> QueueAsync(string requestId, AgentDefinitionSnapshot definition,
        AgentRunTrigger trigger, bool allowHostedInference, CancellationToken ct, AgentRunAuthorization? authorization = null,
        AgentScheduleSlot? schedule = null)
    {
        if (!allowHostedInference)
        {
            throw new InvalidOperationException("Authorize sending the selected inputs to the hosted AI service before starting an agent.");
        }

        var input = new AgentRunInput(Guid.NewGuid(), definition, trigger, allowHostedInference, authorization) { Schedule = schedule };
        if (!input.IsValid)
        {
            throw new ArgumentException("The agent definition revision or run configuration is invalid.", nameof(definition));
        }

        var workflow = trigger == AgentRunTrigger.EntryPoint ? workflows.Find(definition) : null;
        return await jobs.QueueAsync(new TabWorkRequest(requestId, workflow?.Source ?? "agents",
            workflow?.ActionTitle ?? "Run agent",
            Detail: JsonSerializer.Serialize(input), Kind: workflow?.Kind ?? AgentJobKinds.Run), ct);
    }

    // A scheduler must save this approval with the owner's schedule, not mint a new approval when a slot fires.
    public Task<AgentRunAuthorization> AuthorizeAsync(AgentDefinitionSnapshot definition, CancellationToken ct) =>
        new AgentRunInput(Guid.NewGuid(), definition, AgentRunTrigger.Cron, true).IsValid
            ? tools.AuthorizeAsync(definition, ct)
            : throw new ArgumentException("The agent definition revision or run configuration is invalid.", nameof(definition));

    public async Task<AgentRunState?> GetAsync(Guid id, CancellationToken ct) =>
        await store.FindAsync(id, ct) is { } run
            ? new(run.Job.Id, run.Input.Definition.Id, run.Input.Definition.Revision, run.Input.Trigger, run.Job.Status,
                run.Job.CreatedAt, run.Job.StartedAt, run.Job.UpdatedAt, run.Job.CompletedAt, run.Job.Message, run.Job.Error)
            : null;
}

internal sealed class AgentRunAdmission(BuiltInAgentCatalog definitions, IJobStateStore jobs, AgentWorkflows workflows)
    : IJobAdmissionPolicy, IJobRetryPolicy
{
    private const int MaxSingleRequestLength = 256_000;
    // The default JSON encoder can use six characters per UTF-16 code unit; approved selections are stored twice.
    private const int MaxTreeRequestLength = MaxSingleRequestLength + AgentSubagents.MaxTotal * 242_000;

    public JobKind Kind => AgentJobKinds.Run;

    public async Task<bool> CanRetryAsync(Guid originalJobId, TayOsDbContextBase db, CancellationToken ct)
    {
        var original = await jobs.Query(db).SingleAsync(job => job.Id == originalJobId, ct);
        if (AgentRunStore.ReadInput(original, jobs) is not { Authorization: { } approval } input
            || approval.OwnerId != db.RequiredOwnerId || !approval.Matches(input.Definition))
        {
            return false;
        }
        if (input.Definition.Id.StartsWith(SavedPrivateAgent.IdPrefix, StringComparison.Ordinal))
        {
            try
            {
                await PrivateAgentStore.RequireAvailableAsync(input.Definition, db, definitions, ct);
            }
            catch (JobFailedException error) when (error.ErrorCode is "agent_definition_unavailable" or "agent_definition_stale"
                or AgentSubagents.UnavailableCode)
            {
                return false;
            }
        }
        return input.Schedule is not { } slot || await AgentScheduleStore.AdmitRetryAsync(db, slot, original.ExecutionId, jobs, ct);
    }

    public Task<JobAdmissionDecision> AdmitAsync(ITayOsUser user, TabWorkRequest request, TayOsDbContextBase db, CancellationToken ct) =>
        AdmitAsync(user, request, Read(request), Kind, db, ct);

    internal async Task<JobAdmissionDecision> AdmitAsync(ITayOsUser user, TabWorkRequest request, AgentRunInput input, JobKind kind,
        TayOsDbContextBase db, CancellationToken ct)
    {
        if (user.Id != db.RequiredOwnerId)
        {
            throw AgentRunToolBindings.AccessChanged();
        }
        definitions.Validate(input.Definition);
        var workflow = workflows.Find(input.Definition);
        if (workflow is not null
            ? kind != workflow.Kind || input.Trigger != AgentRunTrigger.EntryPoint
            : kind != Kind)
        {
            throw (workflow ?? workflows.ForKind(kind))?.EntryPointRequired() ?? AgentRunStore.UnreadableConfiguration();
        }
        var agents = UserAgents.Of(user);
        if (input.Definition.Id.StartsWith(SavedPrivateAgent.IdPrefix, StringComparison.Ordinal))
        {
            await agents.PrivateStore.RequireCurrentAsync(input.Definition, db, ct);
        }
        if (request.ConnectionAlias is not null)
        {
            throw AgentRunToolBindings.AccessChanged();
        }
        if (input.Authorization is { } approval)
        {
            await agents.Tools.BindApprovedAsync(input.Definition, approval, ct);
        }
        else if (input.Trigger == AgentRunTrigger.Cron)
        {
            throw AgentRunToolBindings.NotAuthorized();
        }
        else
        {
            input = input with { Authorization = await agents.Tools.AuthorizeAsync(input.Definition, ct) };
        }
        if (input.Trigger == AgentRunTrigger.Cron)
        {
            // A cron run needs a persisted, enabled schedule at the same revision and an unhandled due instant.
            await AgentScheduleStore.AdmitAsync(db, input.Schedule, jobs, ct);
        }
        return new(null)
        {
            ProtectedInput = JsonSerializer.Serialize(input),
            Payload = JsonSerializer.Serialize(input.ToPayload())
        };
    }

    public async Task OnQueuedAsync(TabWorkRequest request, Guid jobId, TayOsDbContextBase db, CancellationToken ct)
    {
        if (Read(request).Schedule is { } slot)
        {
            await AgentScheduleStore.RecordQueuedAsync(db, slot, jobId, ct);
        }
    }

    internal static AgentRunInput Read(TabWorkRequest request)
    {
        if (request.Detail is { Length: <= MaxTreeRequestLength } json)
        {
            try
            {
                if (JsonSerializer.Deserialize<AgentRunInput>(json) is { IsValid: true, HostedInferenceApproved: true } input)
                {
                    if (input.Definition.Subagents.Length > 0 || json.Length <= MaxSingleRequestLength)
                    {
                        return input;
                    }
                }
            }
            catch (JsonException)
            {
                throw new ArgumentException("Invalid agent run configuration.", nameof(request));
            }
        }

        throw new ArgumentException("A valid agent run configuration is required.", nameof(request));
    }
}

internal interface IAgentRunStore
{
    Task<(JobState Job, AgentRunInput Input)?> FindAsync(Guid id, CancellationToken ct);
}

internal sealed class AgentRunStore(ITayOsUser user, Func<IJobStateStore> jobStore, AgentWorkflows workflows) : IAgentRunStore
{
    public async Task<(JobState Job, AgentRunInput Input)?> FindAsync(Guid id, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var jobs = jobStore();
        var kinds = workflows.RunKinds;
        var job = await jobs.Query(db).SingleOrDefaultAsync(job => job.Id == id && kinds.Contains(job.Kind), ct);
        if (job is null)
        {
            return null;
        }

        return (job, ReadInput(job, jobs) ?? throw UnreadableConfiguration());
    }

    internal static AgentRunInput? ReadInput(JobState job, IJobStateStore jobs) =>
        jobs.TryReadInput(job, out var json) ? ReadInput(json) : null;

    internal static AgentRunInput? ReadInput(string? json)
    {
        if (json is not null)
        {
            try
            {
                if (JsonSerializer.Deserialize<AgentRunInput>(json) is { IsValid: true } input)
                {
                    return input;
                }
            }
            catch (JsonException)
            {
                return null;
            }
        }

        return null;
    }

    internal static JobFailedException UnreadableConfiguration() => new("agent_run_configuration",
        "The saved agent run configuration cannot be read. Start a new run with a configured definition.");
}

internal static class AgentRunRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddAgentRuns()
        {
            var services = builder.Builder.Services;
            if (services.Any(service => service.ServiceType == typeof(AgentRunAdmission)))
            {
                return builder;
            }
            // Resolve the catalog at startup, after every plugin has registered its tools and definitions.
            services.AddOptions<AgentRunOptions>().BindConfiguration("AgentRuns")
                .Configure<IConfiguration>((options, configuration) =>
                    options.RunTimeout = configuration.GetValue("Copilot:RunTimeout", options.RunTimeout))
                .Validate(options => options.RunTimeout > TimeSpan.Zero, "Copilot:RunTimeout must be positive.")
                .Validate(options => options.TreeRunTimeout > TimeSpan.Zero, "AgentRuns:TreeRunTimeout must be positive.")
                .Validate<BuiltInAgentCatalog>((_, _) => true).ValidateOnStart();
            services.TryAddScoped<AgentRunAdmission>();
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobAdmissionPolicy, AgentRunAdmission>(
                provider => provider.GetRequiredService<AgentRunAdmission>()));
            services.TryAddSingleton<AgentWorkflows>();
            services.TryAddScoped<IAgentWorkflowRuns, AgentWorkflowRuns>();
            return builder.AddUserAgents().AddAgentSourceAccess().AddBuiltInAgentCatalog()
                .AddAgentSchedules().AddAgentDefinitionReviews().AddWorkItemViews<AgentRunViews>()
                .AddJob<AgentRunPayload, AgentRunJobHandler>(AgentJobKinds.Run, replaySafe: true, lane: "agent-runs",
                connection: JobConnection.None, createPayload: request => AgentRunAdmission.Read(request).ToPayload(),
                progress: (progress, _, result) => AgentRunTree.ProjectProgress(progress, result));
        }
    }
}
