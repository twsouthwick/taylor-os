using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services.News;

namespace TayOs.Services.AgentRuns;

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

internal sealed record AgentRunToolSelection(string Id, AgentRunTarget Target);

internal sealed record AgentDefinitionSnapshot(string Id, string Revision, string Instructions, AgentRunToolSelection[] Tools)
{
    public string? BuiltInTitle { get; init; }
    public string? BuiltInFingerprint { get; init; }
    public string? PrivateTitle { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CardOutput { get; init; }
}

/// <summary>The schedule revision and due instant a cron run was dispatched for.</summary>
internal sealed record AgentScheduleSlot(Guid ScheduleId, int Revision, DateTimeOffset DueUtc);

internal sealed record AgentRunInput(Guid SnapshotId, AgentDefinitionSnapshot Definition, AgentRunTrigger Trigger,
    bool HostedInferenceApproved, AgentRunAuthorization? Authorization = null)
{
    public AgentScheduleSlot? Schedule { get; init; }

    internal bool IsValid => SnapshotId != Guid.Empty && Enum.IsDefined(Trigger)
        && (Schedule is null || (Trigger == AgentRunTrigger.Cron && Schedule.ScheduleId != Guid.Empty && Schedule.Revision > 0))
        && Definition is not null && IsReference(Definition.Id, 128) && IsReference(Definition.Revision, 128)
        && !string.IsNullOrWhiteSpace(Definition.Instructions) && Definition.Instructions.Length <= 16_000
        && (Definition.PrivateTitle is null || (Definition.BuiltInTitle is null && IsReference(Definition.PrivateTitle, 160)))
        && (Definition.BuiltInTitle is null ? Definition.BuiltInFingerprint is null
            : IsReference(Definition.BuiltInTitle, 160) && Definition.BuiltInFingerprint is { Length: 64 })
        && Definition.Tools is { Length: <= 16 } && Definition.Tools.All(selection => selection is not null
            && IsReference(selection.Id, 128) && IsValidTarget(selection.Target))
        && Definition.Tools.Select(selection => selection.Id).Distinct(StringComparer.Ordinal).Count() == Definition.Tools.Length
        && (Authorization is null || Authorization.Matches(Definition.Tools));

    internal static bool IsValidTarget(AgentRunTarget target) => target switch
    {
        AgentAccountTarget account => IsReference(account.Alias, 64),
        AgentCalendarTarget calendar => IsReference(calendar.AccountAlias, 64) && IsReference(calendar.CalendarId, 512),
        AgentFeedTarget feed => feed.FeedId != Guid.Empty,
        AgentOwnerTarget => true,
        AgentNamedTarget named => IsReference(named.Key, 512),
        _ => false
    };

    private static bool IsReference(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && !value.Any(char.IsControl);
}

internal sealed record AgentRunPayload(Guid SnapshotId);

internal sealed record AgentRunState(Guid Id, string DefinitionId, string Revision, AgentRunTrigger Trigger,
    WorkItemStatus Status, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt, string Message, string? Error);

/// <summary>One owner-scoped start path for all triggers. Callers must obtain explicit hosted inference authorization.</summary>
internal sealed class AgentRunService(IAgentOrchestratorService jobs, IAgentRunStore store, AgentRunToolBindings tools)
{
    internal static readonly JobKind Kind = new("RunAgent");

    public async Task<Guid> StartAsync(string requestId, AgentDefinitionSnapshot definition, AgentRunTrigger trigger,
        bool allowHostedInference, CancellationToken ct, AgentRunAuthorization? authorization = null)
        => Guid.Parse((await QueueAsync(requestId, definition, trigger, allowHostedInference, ct, authorization)).Id);

    internal async Task<WorkItemProgress> QueueAsync(string requestId, AgentDefinitionSnapshot definition,
        AgentRunTrigger trigger, bool allowHostedInference, CancellationToken ct, AgentRunAuthorization? authorization = null,
        AgentScheduleSlot? schedule = null)
    {
        if (!allowHostedInference)
        {
            throw new InvalidOperationException("Authorize sending the selected inputs to hosted Copilot before starting an agent.");
        }

        var input = new AgentRunInput(Guid.NewGuid(), definition, trigger, allowHostedInference, authorization) { Schedule = schedule };
        if (!input.IsValid)
        {
            throw new ArgumentException("The agent definition revision or run configuration is invalid.", nameof(definition));
        }

        var digest = NewsDigestAgent.Matches(definition) && trigger == AgentRunTrigger.EntryPoint;
        return await jobs.QueueAsync(new TabWorkRequest(requestId, digest ? NewsRefreshRequest.Source : "agents",
            digest ? NewsDigestAgent.ActionTitle : "Run agent",
            Detail: JsonSerializer.Serialize(input), Kind: digest ? NewsJobKinds.DigestNews : Kind), ct);
    }

    // A scheduler must save this approval with the owner's schedule, not mint a new approval when a slot fires.
    public Task<AgentRunAuthorization> AuthorizeAsync(AgentDefinitionSnapshot definition, CancellationToken ct) =>
        new AgentRunInput(Guid.NewGuid(), definition, AgentRunTrigger.Cron, true).IsValid
            ? tools.AuthorizeAsync(definition.Tools, ct)
            : throw new ArgumentException("The agent definition revision or run configuration is invalid.", nameof(definition));

    public async Task<AgentRunState?> GetAsync(Guid id, CancellationToken ct) =>
        await store.FindAsync(id, ct) is { } run
            ? new(run.Job.Id, run.Input.Definition.Id, run.Input.Definition.Revision, run.Input.Trigger, run.Job.Status,
                run.Job.CreatedAt, run.Job.StartedAt, run.Job.UpdatedAt, run.Job.CompletedAt, run.Job.Message, run.Job.Error)
            : null;
}

internal sealed class AgentRunAdmission(AgentRunToolBindings tools, BuiltInAgentCatalog definitions,
    PrivateAgentStore privateAgents, ProtectedCache protection) : IJobAdmissionPolicy, IJobRetryPolicy
{
    public JobKind Kind => AgentRunService.Kind;

    public async Task<bool> CanRetryAsync(Guid originalJobId, TayOsDbContextBase db, CancellationToken ct)
    {
        var platform = (TayOsDbContext)db;
        var original = await platform.Jobs.AsNoTracking().SingleAsync(job => job.Id == originalJobId, ct);
        return AgentRunStore.ReadInput(original, protection) is { Definition: var definition } input
            && (!definition.Id.StartsWith(SavedPrivateAgent.IdPrefix, StringComparison.Ordinal)
                || await PrivateAgentStore.IsActiveAsync(platform, definition.Id, ct))
            && (input.Schedule is not { } slot || await AgentScheduleStore.AdmitRetryAsync(platform, slot, original.ExecutionId, ct));
    }

    public Task<JobAdmissionDecision> AdmitAsync(TabWorkRequest request, TayOsDbContextBase db, CancellationToken ct) =>
        AdmitAsync(request, Read(request), Kind, db, ct);

    internal async Task<JobAdmissionDecision> AdmitAsync(TabWorkRequest request, AgentRunInput input, JobKind kind,
        TayOsDbContextBase db, CancellationToken ct)
    {
        definitions.Validate(input.Definition);
        if (NewsDigestAgent.Matches(input.Definition)
            ? kind != NewsJobKinds.DigestNews || input.Trigger != AgentRunTrigger.EntryPoint
            : kind != Kind)
        {
            throw NewsDigestAgent.EntryPointRequired();
        }
        if (input.Definition.Id.StartsWith(SavedPrivateAgent.IdPrefix, StringComparison.Ordinal))
        {
            await privateAgents.RequireCurrentAsync(input.Definition, db, ct);
        }
        if (request.ConnectionAlias is not null)
        {
            throw AgentRunToolBindings.AccessChanged();
        }
        if (input.Authorization is { } approval)
        {
            await tools.BindApprovedAsync(approval, ct);
        }
        else if (input.Trigger == AgentRunTrigger.Cron)
        {
            throw AgentRunToolBindings.NotAuthorized();
        }
        else
        {
            input = input with { Authorization = await tools.AuthorizeAsync(input.Definition.Tools, ct) };
        }
        if (input.Trigger == AgentRunTrigger.Cron)
        {
            // A cron run needs a persisted, enabled schedule at the same revision and an unhandled due instant.
            await AgentScheduleStore.AdmitAsync((TayOsDbContext)db, input.Schedule, ct);
        }
        return new(null)
        {
            ProtectedInput = JsonSerializer.Serialize(input),
            Payload = JsonSerializer.Serialize(new AgentRunPayload(input.SnapshotId))
        };
    }

    public async Task OnQueuedAsync(TabWorkRequest request, Guid jobId, TayOsDbContextBase db, CancellationToken ct)
    {
        if (Read(request).Schedule is { } slot)
        {
            await AgentScheduleStore.RecordQueuedAsync((TayOsDbContext)db, slot, jobId, ct);
        }
    }

    internal static AgentRunInput Read(TabWorkRequest request)
    {
        if (request.Detail is { Length: <= 256_000 } json)
        {
            try
            {
                if (JsonSerializer.Deserialize<AgentRunInput>(json) is { IsValid: true, HostedInferenceApproved: true } input)
                {
                    return input;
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
    Task<(Job Job, AgentRunInput Input)?> FindAsync(Guid id, CancellationToken ct);
}

internal sealed class AgentRunStore(IUserDbContextFactory contexts, ProtectedCache protection) : IAgentRunStore
{
    public async Task<(Job Job, AgentRunInput Input)?> FindAsync(Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(job => job.Id == id
            && (job.Kind == AgentRunService.Kind || (job.Kind == NewsJobKinds.DigestNews && job.ProtectedInput != null)), ct);
        if (job is null)
        {
            return null;
        }

        return (job, ReadInput(job, protection) ?? throw UnreadableConfiguration());
    }

    internal static AgentRunInput? ReadInput(Job job, ProtectedCache protection) =>
        ReadInput(job.OwnerId, job.ExecutionId, job.ProtectedInput, protection);

    internal static AgentRunInput? ReadInput(Guid ownerId, Guid executionId, string? protectedInput, ProtectedCache protection)
    {
        if (protectedInput is { } ciphertext)
        {
            try
            {
                var json = protection.ForJobInput(ownerId, executionId).Unprotect(ciphertext);
                if (JsonSerializer.Deserialize<AgentRunInput>(json) is { IsValid: true } input)
                {
                    return input;
                }
            }
            catch (Exception exception) when (exception is CryptographicException or JsonException)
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
            if (services.Any(service => service.ServiceType == typeof(IJobAdmissionPolicy)
                && service.ImplementationType == typeof(AgentRunAdmission)))
            {
                return builder;
            }
            // Resolve the catalog at startup, after every plugin has registered its tools and definitions.
            services.AddOptions<AgentRunOptions>().BindConfiguration("AgentRuns")
                .Validate<BuiltInAgentCatalog>((_, _) => true).ValidateOnStart();
            services.TryAddScoped<AgentRunService>();
            services.TryAddScoped<IAgentRunStore, AgentRunStore>();
            services.TryAddScoped<AgentRunToolBindings>();
            services.TryAddScoped<AgentRunAdmission>();
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobAdmissionPolicy, AgentRunAdmission>());
            return builder.AddAgentSourceAccess().AddBuiltInAgentCatalog().AddPrivateAgentStore()
                .AddAgentSchedules()
                .AddJob<AgentRunPayload, AgentRunJobHandler>(AgentRunService.Kind, replaySafe: true, lane: "agent-runs",
                connection: JobConnection.None, createPayload: request => new(AgentRunAdmission.Read(request).SnapshotId));
        }
    }
}
