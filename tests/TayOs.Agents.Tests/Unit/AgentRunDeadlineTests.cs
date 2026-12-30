using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Testing.Plugin;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class AgentRunDeadlineTests
{
    [Fact]
    public void AgentTreeTimeoutMustBePositive()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration["AgentRuns:TreeRunTimeout"] = "00:00:00";
        builder.TayOs.AddAgentRuns();
        using var services = builder.Services.BuildServiceProvider();

        var error = Assert.Throws<OptionsValidationException>(() => services.GetRequiredService<IOptions<AgentRunOptions>>().Value);
        Assert.Contains("AgentRuns:TreeRunTimeout must be positive.", error.Failures);
    }

    [Fact]
    public async Task DeadlineWhileBindingAnUncooperativeToolRequeuesWithoutAResult()
    {
        var test = new Harness();
        var claims = Substitute.For<IJobClaimStore>();
        claims.ClaimAsync(default).Returns(test.Claim);
        await using var services = test.BuildServices(registrations =>
            registrations.AddSingleton(claims).AddSingleton(test.Leases)
                .AddScoped<IJobHandler<AgentRunPayload>>(sp => test.Handler(sp.GetRequiredService<BuiltInAgentCatalog>())));
        using var worker = new JobWorker(new JobSignals(), services.GetRequiredService<IOwnerScopeFactory>(),
            [JobRegistration.For<AgentRunPayload>(AgentJobKinds.Run, replaySafe: true)],
            Options.Create(new JobRunnerOptions { PollInterval = Harness.Deadline * 2 }),
            test.Time, NullLogger<JobWorker>.Instance, Substitute.For<ITransientFailureDetector>());
        try
        {
            var execution = worker.ClaimAndRunAsync(default);
            var bindingToken = await test.Tool.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            test.Time.Advance(Harness.Deadline);

            Assert.True(await execution.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.True(bindingToken.IsCancellationRequested);
            Assert.False(test.Tool.Result.Task.IsCompleted);
            await test.Leases.Received(1).FinishAsync(test.Claim, WorkItemStatus.Queued, Arg.Any<string>(),
                "copilot_timeout", null, Arg.Any<TimeSpan>(), default, requireCancellation: false);
            Assert.Empty(test.Agents.ReceivedCalls());
        }
        finally
        {
            test.Tool.Result.TrySetResult(null);
        }
    }

    [Fact]
    public async Task CallerCancellationWhileBindingIsNotATimeout()
    {
        var test = new Harness();
        using var cancellation = new CancellationTokenSource();
        await using var services = test.BuildServices();
        await using var user = await services.GetRequiredService<TayOsUsers>().OpenAsync(TestUsers.Identity(test.Claim.OwnerId));
        try
        {
            var handler = test.Handler(services.GetRequiredService<BuiltInAgentCatalog>());
            var execution = handler.RunAsync(test.Payload, TestUsers.Execution(test.Claim, test.Leases, user: user), cancellation.Token);
            var bindingToken = await test.Tool.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await cancellation.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.True(bindingToken.IsCancellationRequested);
            Assert.False(test.Tool.Result.Task.IsCompleted);
            Assert.Empty(test.Agents.ReceivedCalls());
        }
        finally
        {
            test.Tool.Result.TrySetResult(null);
        }
    }

    private sealed class Harness
    {
        public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(1);
        private readonly IAgentRunStore _store = Substitute.For<IAgentRunStore>();
        private readonly IOptionsMonitor<AgentRunOptions> _options = Substitute.For<IOptionsMonitor<AgentRunOptions>>();
        private readonly ITransientFailureDetector _failures = Substitute.For<ITransientFailureDetector>();
        public IJobLeaseStore Leases { get; } = Substitute.For<IJobLeaseStore>();
        public IAgentFactory Agents { get; } = Substitute.For<IAgentFactory>();
        public StalledAccess Tool { get; } = new();
        public FakeTimeProvider Time { get; } = new();
        public AgentRunPayload Payload { get; }
        public JobSnapshot Claim { get; }

        public Harness()
        {
            var owner = TestUsers.Identity(Guid.NewGuid());
            var selection = new AgentRunToolSelection(TestAgentTools.Feed, new AgentFeedTarget(Guid.NewGuid()));
            var input = new AgentRunInput(Guid.NewGuid(), new("test.agent", "v1", "Read the selected feed.",
                [selection]), AgentRunTrigger.Manual, true, new(owner.Id, [new("root", [new(selection, new(Guid.NewGuid()))])]));
            Payload = new(input.SnapshotId);
            Claim = new()
            {
                Id = Guid.NewGuid(), OwnerId = owner.Id, Attempts = 1, ReplaySafe = true,
                Kind = AgentJobKinds.Run, Status = WorkItemStatus.Running, Payload = System.Text.Json.JsonSerializer.Serialize(Payload)
            };
            _store.FindAsync(Claim.Id, Arg.Any<CancellationToken>()).Returns((new AgentRunRecord(Claim.Id, AgentJobKinds.Run, 1, WorkItemStatus.Running, 1, "", default, default), input));
            _options.CurrentValue.Returns(new AgentRunOptions { AllowHostedInference = true, RunTimeout = Deadline });
        }

        public ServiceProvider BuildServices(Action<IServiceCollection>? configure = null)
        {
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
            builder.Services.AddLogging().AddTayOsUserHost();
            builder.Services.AddTaylorOsExecutionScopes();
            builder.Services.AddSingleton(_store).AddSingleton(_failures).AddSingleton<IAgentSourceAccess>(Tool);
            builder.Services.AddSingleton(Substitute.For<ITestAgentReadSource>());
            builder.TayOs.AddAgentRuns().AddTestAgentTools().AddFeatureProvider<IUserFeatureContext, SavedRunLink>(order: 1);
            configure?.Invoke(builder.Services);
            return builder.Services.BuildServiceProvider(validateScopes: true);
        }

        public AgentRunJobHandler Handler(BuiltInAgentCatalog definitions) =>
            new(_options, Time, definitions, new AgentWorkflows([]), _failures);
    }

    private sealed class SavedRunLink(IAgentRunStore store) : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            context.Host.Features.Set(store);
            return next();
        }
    }

    private sealed class StalledAccess : IAgentSourceAccess
    {
        public TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<AgentToolResourceGrant<AgentToolResource>?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<AgentToolResourceGrant<AgentToolResource>?> ReadRevisionAsync(AgentToolScopeProvider scope, ITayOsUser user,
            AgentRunTarget target, CancellationToken ct)
        {
            Started.SetResult(ct);
            return Result.Task;
        }
    }
}
