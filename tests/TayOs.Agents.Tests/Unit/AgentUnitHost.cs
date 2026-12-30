using System.Collections.Immutable;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Time.Testing;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.Agents;
using TayOs.Testing.Fakes;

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
    public bool AllowHostedInference { get; init; } = true;

    public TayOsTestHost Build() =>
        new TayOsTestHost()
            .With<IAgentScheduleStore>(Schedules)
            .With(PrivateAgents)
            .With<IHiddenBuiltInAgentStore>(HiddenBuiltIns)
            .With<TimeProvider>(new FakeTimeProvider(Now))
            .With<IDataProtectionProvider>(new EphemeralDataProtectionProvider())
            .With<ITransientFailureDetector>(new NoTransientFailures())
            .Configure(tayOs =>
            {
                tayOs.Builder.Configuration["AgentRuns:AllowHostedInference"] = AllowHostedInference ? "true" : "false";
                tayOs.AddBuiltInAgent(Agent);
                // This project also compiles the module's source, so name the entry point's type.
#pragma warning disable CS0436
                AgentsModule.AddAgents(tayOs);
#pragma warning restore CS0436
            });

    private sealed class NoTransientFailures : ITransientFailureDetector
    {
        public bool IsTransient(Exception? exception) => false;
    }
}
