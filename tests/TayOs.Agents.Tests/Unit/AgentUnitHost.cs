using System.Collections.Immutable;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.Agents;
using TayOs.Testing.Fakes;
using TayOs.Testing.Plugin;

namespace TayOs.Tests.Unit;

/// <summary>An Agents host over in-memory stores, with a built-in agent that reads no sources.</summary>
internal sealed class AgentUnitHost
{
    public static readonly DateTimeOffset Now = new(2026, 12, 21, 16, 55, 0, TimeSpan.Zero);
    public static readonly BuiltInAgentDefinition Agent = new("test.schedule", "1", "Scheduled agent",
        "A synthetic agent without sources.", "Summarize nothing.", ImmutableArray<BuiltInAgentTool>.Empty);

    // The key the schedules page lists for the built-in agent's version.
    public static readonly string AgentKey = $"builtin|{Agent.Id}|{Agent.Version}";

    public InMemoryAgentScheduleStore Schedules { get; init; } = new();
    public IPrivateAgentStore PrivateAgents { get; init; } = new InMemoryPrivateAgentStore();
    public InMemoryHiddenBuiltInAgentStore HiddenBuiltIns { get; } = new();
    public InMemoryAgentRunRecordStore Runs { get; } = new();
    public FakeTimeProvider Time { get; } = new(Now);
    public BuiltInAgentDefinition[] BuiltIns { get; init; } = [Agent];
    public Action<ITayOsBuilder>? ConfigureAgents { get; init; }
    public Func<IAgentRunRecordStore, IAgentRunRecordStore>? DecorateRuns { get; init; }

    /// <summary>Synthetic sources for the test agent tools, which are added only when this is set.</summary>
    public TestSources? Sources { get; init; }
    public bool ImageTool { get; init; }

    /// <summary>Whether the test named tool lists its sources for the owner to choose from instead of accepting any key.</summary>
    public bool ListPluginSources { get; init; }

    public AgentOwnerScopes Scopes => field ??= new(this);
    public bool AllowHostedInference { get; init; } = true;

    /// <summary>The keys that protect saved agents, which hosts share to read the same owner's saved data.</summary>
    public IDataProtectionProvider Protection { get; init; } = new EphemeralDataProtectionProvider();

    /// <summary>Which exceptions the host treats as a transient database failure. None by default.</summary>
    public Func<Exception, bool> IsTransient { get; init; } = _ => false;

    public TayOsTestHost Build()
    {
        var host = (Sources is null ? new TayOsTestHost() : new TayOsTestHost().With<ITestAgentReadSource>(Sources))
            .With<IAgentScheduleStore>(Schedules)
            .With<IDueAgentSchedules>(Schedules)
            .With<IOwnerScopeFactory>(Scopes)
            .With(PrivateAgents)
            .With<IHiddenBuiltInAgentStore>(HiddenBuiltIns)
            .With(DecorateRuns?.Invoke(Runs) ?? Runs)
            // Admission reads job states only to retry a run, which PostgreSQL tests cover.
            .With(Substitute.For<IJobStateStore>())
            .With<TimeProvider>(Time)
            .With(Protection)
            .With<ITransientFailureDetector>(new TransientFailures(IsTransient))
            .Configure(tayOs =>
            {
                tayOs.Builder.Configuration["AgentRuns:AllowHostedInference"] = AllowHostedInference ? "true" : "false";
                foreach (var agent in BuiltIns)
                {
                    tayOs.AddBuiltInAgent(agent);
                }
                if (Sources is not null)
                {
                    tayOs.AddTestAgentTools(ListPluginSources);
                    if (ImageTool)
                    {
                        tayOs.AddTestAgentImageTool();
                    }
                }
                ConfigureAgents?.Invoke(tayOs);
                // This project also compiles the module's source, so name the entry point's type.
#pragma warning disable CS0436
                AgentsModule.AddAgents(tayOs);
#pragma warning restore CS0436
            });
        Scopes.Host = host;
        return host;
    }

    /// <summary>Opens a user whose jobs queue to an <see cref="AgentJobs"/> and whose agents reply through <paramref name="chat"/>.</summary>
    public async Task<(TayOsTestHost.OpenedUser User, AgentJobs Jobs)> OpenAsync(TayOsTestHost host, IChatClient? chat = null,
        Guid? ownerId = null)
    {
        var owner = ownerId ?? Guid.NewGuid();
        if (!Scopes.Jobs.TryGetValue(owner, out var jobs))
        {
            Scopes.Jobs[owner] = jobs = new AgentJobs(Runs, Time);
        }
        var user = await host.OpenUserAsync(owner, features =>
        {
            features.Set<IAgentOrchestratorService>(jobs);
            features.Set(chat);
            if (Sources is { } sources && sources.Owner == owner)
            {
                foreach (var alias in sources.AccountAliases)
                    features.AddKeyed<IConnectedAccount>(alias, new SourceAccount(alias, sources.DataUse.GetValueOrDefault(alias)));
            }
        });
        jobs.User = user;
        return (user, jobs);
    }

    private sealed class SourceAccount(string alias, AccountDataUse? dataUse) : IConnectedAccount
    {
        public string Alias => alias;
        public string DisplayName => $"Account {alias}";
        public AccountProviderKind Provider { get; } = new("test", "Test");
        public IFeatureCollection Features { get; } = new FeatureCollection { [typeof(AccountDataUse)] = dataUse };
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed class TransientFailures(Func<Exception, bool> transient) : ITransientFailureDetector
    {
        public bool IsTransient(Exception? exception) => exception is not null && transient(exception);
    }
}
