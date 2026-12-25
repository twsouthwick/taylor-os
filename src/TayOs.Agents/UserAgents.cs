namespace TayOs.Agents;

internal sealed class UserAgentsLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var user = context.Host;
        var services = context.Services;
        var agents = new UserAgents(user, services);
        user.Features.Set(agents);
        user.Features.Set<IUserAgents>(agents);
        user.Features.Set<IAgentWorkflowEntryPoints>(agents);
        user.Features.Set<IAgentRunStore>(new AgentRunStore(user, services.GetRequiredService<IJobStateStore>,
            services.GetRequiredService<AgentWorkflows>()));
        return next();
    }
}

internal sealed class UserAgents(ITayOsUser user, IServiceProvider services) : IUserAgents, IAgentWorkflowEntryPoints
{
    internal IAgentRunStore RunStore => user.Features.Get<IAgentRunStore>()
        ?? throw new InvalidOperationException("The Taylor OS user wasn't opened with an agent run store.");

    internal AgentScheduleStore ScheduleStore => field ??= Create<AgentScheduleStore>(user);
    internal PrivateAgentStore PrivateStore => field ??= Create<PrivateAgentStore>(user);
    internal AgentRunToolBindings Tools => field ??= Create<AgentRunToolBindings>(user, services);
    internal AgentSourceChoices Sources => field ??= Create<AgentSourceChoices>(user);
    internal AgentRunService Runs => field ??= Create<AgentRunService>(user.Jobs, RunStore, Tools);
    internal AgentScheduleDispatcher Dispatcher => field ??= Create<AgentScheduleDispatcher>(ScheduleStore, Runs);
    internal AgentWorkflowEntryPoints Workflows => field ??= Create<AgentWorkflowEntryPoints>(Runs);

    public IAgentRunHistory History => field ??= Create<AgentRunHistory>(user, user.Jobs);
    public IBuiltInAgents BuiltIn => field ??= Create<BuiltInAgents>(Tools, Sources, Runs);
    public IPrivateAgents PrivateAgents => field ??= Create<PrivateAgents>(PrivateStore, Tools, Sources, Runs);
    public IAgentSchedules Schedules => field ??= Create<AgentSchedules>(ScheduleStore, PrivateStore, Tools, Sources, Runs);

    Task<AgentWorkflowStart?> IAgentWorkflowEntryPoints.StartAsync(JobKind kind, CancellationToken ct) =>
        Workflows.StartAsync(kind, ct);

    // Module scopes still have keyed DI forwarders. Resolve them in this user's scope, after its links have run.
    internal AgentToolScopeProvider? Scope(Type resourceType) =>
        services.GetKeyedService<AgentToolScopeProvider>(resourceType);

    internal static UserAgents Of(ITayOsUser user) => user.Features.Get<UserAgents>()
        ?? throw new InvalidOperationException("The Taylor OS user wasn't opened with Agents stores.");

    private T Create<T>(params object[] arguments) => ActivatorUtilities.CreateInstance<T>(services, arguments);
}

internal static class UserAgentsRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddUserAgents()
        {
            var services = builder.Builder.Services;
            Forward(services, user => user.Agents.History);
            Forward(services, user => user.Agents.BuiltIn);
            Forward(services, user => user.Agents.PrivateAgents);
            Forward(services, user => user.Agents.Schedules);
            Forward<IAgentWorkflowEntryPoints>(services, user => UserAgents.Of(user).Workflows);
            return builder.AddFeatureProvider<IUserFeatureContext, UserAgentsLink>();
        }
    }

    private static void Forward<T>(IServiceCollection services, Func<ITayOsUser, T> get) where T : class =>
        services.TryAddScoped(provider => get(provider.GetRequiredService<ITayOsUser>()));
}
