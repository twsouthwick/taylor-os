using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace TayOs.Agents;

internal sealed class UserAgentsLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var user = context.Host;
        var agents = context.Services.GetRequiredService<UserAgentsFactory>().Create(user);
        user.Features.Set(agents);
        user.Features.Set<IUserAgents>(agents);
        user.Features.Set<IAgentWorkflowEntryPoints>(agents);
        user.SetAgentToolScope<AgentOwnerResource>(() => new AgentOwnerScope(user));
        user.Features.Set<IAgentRunStore>(agents.CreateRunStore());
        return next();
    }
}

/// <summary>
/// Creates a user's Agents stores from the services they need. The user scope is passed only to tool bindings, which hand
/// it to the tools they read.
/// </summary>
internal sealed class UserAgentsFactory(IServiceProvider services, IAgentScheduleStore schedules,
    IPrivateAgentStore privateAgents, IHiddenBuiltInAgentStore hiddenBuiltIns, IAgentRunRecordStore runRecords, IAgentSourceAccess access,
    IOwnerChangePublisher changes, TimeProvider time, ILoggerFactory loggers, BuiltInAgentCatalog builtIns,
    AgentWorkflows workflows, IOptionsMonitor<AgentRunOptions> options, IDataProtectionProvider? protection = null,
    ITransientFailureDetector? failures = null)
{
    public IServiceProvider Services => services;
    public IAgentScheduleStore ScheduleRows => schedules;
    public IPrivateAgentStore PrivateAgentRows => privateAgents;
    public IHiddenBuiltInAgentStore HiddenBuiltIns => hiddenBuiltIns;
    public IAgentRunRecordStore RunRecords => runRecords;
    public IAgentSourceAccess Access => access;
    public IOwnerChangePublisher Changes => changes;
    public TimeProvider Time => time;
    public ILoggerFactory Loggers => loggers;
    public BuiltInAgentCatalog BuiltIns => builtIns;
    public AgentWorkflows Workflows => workflows;
    public IOptionsMonitor<AgentRunOptions> Options => options;
    public IDataProtectionProvider Protection => protection ?? throw Missing<IDataProtectionProvider>();
    public ITransientFailureDetector Failures => failures ?? throw Missing<ITransientFailureDetector>();

    public UserAgents Create(ITayOsUser user) => new(user, this);

    private static InvalidOperationException Missing<T>() =>
        new($"Agents need {typeof(T).Name}, which the host hasn't registered.");
}

internal sealed class UserAgents(ITayOsUser user, UserAgentsFactory deps) : IUserAgents, IAgentWorkflowEntryPoints
{
    internal IAgentRunStore RunStore => user.Features.Get<IAgentRunStore>()
        ?? throw new InvalidOperationException("The Taylor OS user wasn't opened with an agent run store.");

    internal AgentScheduleService ScheduleService => field ??= new(user, deps.ScheduleRows, deps.Protection, deps.Changes,
        deps.Time, deps.Loggers.CreateLogger<AgentScheduleService>());
    internal PrivateAgentService PrivateStore => field ??= new(user, deps.PrivateAgentRows, deps.Protection, deps.Changes,
        deps.Loggers.CreateLogger<PrivateAgentService>(), deps.BuiltIns, ScheduleService);
    internal AgentRunToolBindings Tools => field ??= new(user, deps.Services, deps.Access, deps.Failures);
    internal AgentSourceChoices Sources => field ??= new(deps.Options, user);
    internal AgentRunService Runs => field ??= new(user, RunStore, Tools, deps.Workflows);
    internal AgentScheduleDispatcher Dispatcher => field ??= new(ScheduleService, Runs, deps.Options, deps.Time);
    internal AgentWorkflowEntryPoints Workflows => field ??= new(Runs, deps.BuiltIns, deps.Workflows);
    internal AgentDefinitionReviews Reviews => field ??= new(user, deps.RunRecords, Tools, Sources);

    public IAgentRunHistory History => field ??= new AgentRunHistory(user, deps.RunRecords, deps.Workflows,
        deps.Loggers.CreateLogger<AgentRunHistory>());
    public IBuiltInAgents BuiltIn => field ??= new BuiltInAgents(deps.BuiltIns, Tools, Runs, Sources, deps.Workflows, user,
        deps.Changes, deps.HiddenBuiltIns);
    public IPrivateAgents PrivateAgents => field ??= new PrivateAgents(PrivateStore, Tools, Sources, deps.BuiltIns, Runs,
        Reviews, BuiltIn, ScheduleService);
    public IAgentSchedules Schedules => field ??= new AgentSchedules(ScheduleService, deps.BuiltIns, PrivateStore, Tools,
        Sources, Runs, deps.Time, deps.Workflows);

    Task<AgentWorkflowStart?> IAgentWorkflowEntryPoints.StartAsync(JobKind kind, CancellationToken ct) =>
        Workflows.StartAsync(kind, ct);

    internal AgentRunStore CreateRunStore() => new(user, deps.RunRecords, deps.Workflows);

    internal AgentToolScopeProvider? Scope(Type resourceType) => user.GetAgentToolScope(resourceType);

    internal static UserAgents Of(ITayOsUser user) => user.Features.Get<UserAgents>()
        ?? throw new InvalidOperationException("The Taylor OS user wasn't opened with Agents stores.");
}

internal static class UserAgentsRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddUserAgents()
        {
            builder.Builder.Services.TryAddScoped<UserAgentsFactory>();
            builder.Builder.Services.TryAddSingleton<IPrivateAgentStore, PrivateAgentDbStore>();
            builder.Builder.Services.TryAddSingleton<IHiddenBuiltInAgentStore, HiddenBuiltInAgentDbStore>();
            builder.Builder.Services.TryAddSingleton<IAgentRunRecordStore, AgentRunRecordDbStore>();
            return builder.AddFeatureProvider<IUserFeatureContext, UserAgentsLink>();
        }
    }
}
