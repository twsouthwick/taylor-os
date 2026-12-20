using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.AgentRuns;
using TayOs.Testing.Plugin;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class AgentRunDeadlineTests
{
    [Fact]
    public async Task DeadlineWhileBindingAnUncooperativeToolRequeuesWithoutAResult()
    {
        using var test = new Harness();
        var claims = Substitute.For<IJobClaimStore>();
        claims.ClaimAsync(default).Returns(test.Claim);
        var registrations = new ServiceCollection().AddSingleton(claims).AddSingleton(test.Leases)
            .AddScoped<IJobHandler<AgentRunPayload>>(sp => test.Handler(sp.GetRequiredService<ICurrentUser>()));
        registrations.AddTaylorOsExecutionScopes();
        await using var services = registrations.BuildServiceProvider(validateScopes: true);
        using var worker = new JobWorker(new JobSignals(), services.GetRequiredService<IServiceScopeFactory>(),
            [JobRegistration.For<AgentRunPayload>(AgentRunService.Kind, replaySafe: true)],
            Options.Create(new JobRunnerOptions { PollInterval = Harness.Deadline * 2 }),
            test.Time, NullLogger<JobWorker>.Instance);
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
        using var test = new Harness();
        using var cancellation = new CancellationTokenSource();
        try
        {
            var handler = test.Handler(TestUsers.User(test.Claim.OwnerId));
            var execution = handler.RunAsync(test.Payload, new WorkerJobExecution(test.Claim, test.Leases), cancellation.Token);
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

    private sealed class Harness : IDisposable
    {
        public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(1);
        private readonly IAgentRunStore _store = Substitute.For<IAgentRunStore>();
        private readonly IOptionsMonitor<AgentRunOptions> _options = Substitute.For<IOptionsMonitor<AgentRunOptions>>();
        public IJobLeaseStore Leases { get; } = Substitute.For<IJobLeaseStore>();
        public IAgentFactory Agents { get; } = Substitute.For<IAgentFactory>();
        public StalledAccess Tool { get; } = new();
        private readonly ServiceProvider _services;
        private readonly IAgentInferenceConsent _consent = Substitute.For<IAgentInferenceConsent>();
        public FakeTimeProvider Time { get; } = new();
        public AgentRunPayload Payload { get; }
        public JobSnapshot Claim { get; }

        public Harness()
        {
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
            builder.TayOs.AddTestAgentTools();
            _services = builder.Services.BuildServiceProvider();
            var owner = TestUsers.Identity(Guid.NewGuid());
            var selection = new AgentRunToolSelection(TestAgentTools.Feed, new AgentFeedTarget(Guid.NewGuid()));
            var consent = Guid.NewGuid();
            _consent.ReadAsync(Arg.Any<CancellationToken>()).Returns(consent);
            var input = new AgentRunInput(Guid.NewGuid(), new("test.agent", "v1", "Read the selected feed.",
                [selection]), AgentRunTrigger.Manual, true, new(owner.Id, consent, [new(selection, new(Guid.NewGuid()))]));
            Payload = new(input.SnapshotId);
            Claim = new()
            {
                Id = Guid.NewGuid(), OwnerId = owner.Id, ExecutionUser = owner, Attempts = 1, ReplaySafe = true,
                Kind = AgentRunService.Kind, Status = WorkItemStatus.Running, Payload = System.Text.Json.JsonSerializer.Serialize(Payload)
            };
            _store.FindAsync(Claim.Id, Arg.Any<CancellationToken>()).Returns((new Job { Id = Claim.Id }, input));
            _options.CurrentValue.Returns(new AgentRunOptions { AllowHostedInference = true });
        }

        public AgentRunJobHandler Handler(ICurrentUser user) => new(_store, new(_services, user, Tool, _consent), user, Agents,
            Options.Create(new CopilotOptions { RunTimeout = Deadline }), _options, Time, new(_services));

        public void Dispose() => _services.Dispose();
    }

    private sealed class StalledAccess : IAgentSourceAccess
    {
        public TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<AgentSourceRevision?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Guid?> ReadCalendarGrantAsync(string alias, CancellationToken ct) => throw new NotSupportedException();

        public Task<AgentSourceRevision?> ReadRevisionAsync(AgentRunTarget target, CancellationToken ct)
        {
            Started.SetResult(ct);
            return Result.Task;
        }
    }
}
