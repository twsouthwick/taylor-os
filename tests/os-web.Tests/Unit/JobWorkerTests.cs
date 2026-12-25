using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class JobWorkerTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);
    private static readonly JobResult Partial = new([new("sample", "Read", "Read sample")], [], 1, 0);

    [Fact]
    public async Task ClaimUsesSystemScopeAndOverlappingJobsHaveIndependentUsers()
    {
        var kind = JobKind.AnalyzeDashboard;
        var alice = TestClaim(new JobSnapshot { Id = Guid.NewGuid(), OwnerId = Guid.NewGuid(), Kind = kind, Status = WorkItemStatus.Running,
            Payload = JsonSerializer.Serialize(new DashboardJobPayload("dashboard", "Analyze", null)) });
        var bob = TestClaim(alice with { Id = Guid.NewGuid(), OwnerId = Guid.NewGuid() });
        var queue = Substitute.For<IJobLeaseStore>();
        var claims = Substitute.For<IJobClaimStore>();
        claims.ClaimAsync(default).Returns(alice, bob);
        var registrations = new ServiceCollection().AddScoped<IJobClaimStore>(sp =>
        {
            Assert.Throws<UnauthorizedAccessException>(() => sp.GetRequiredService<ICurrentUser>().User);
            return claims;
        });
        registrations.AddScoped<IJobLeaseStore>(sp =>
        {
            Assert.Throws<UnauthorizedAccessException>(() => sp.GetRequiredService<ICurrentUser>().User);
            return queue;
        });
        Func<IServiceProvider, JobContext, Task<JobOutcome>>? run = null;
        registrations.AddScoped<IJobHandler<DashboardJobPayload>>(sp => new DelegateHandler(sp, run!));
        registrations.AddTayOsUserHost().AddLogging().TryAddSingleton(TimeProvider.System);
        registrations.AddTaylorOsExecutionScopes();
        await using var services = registrations.BuildServiceProvider(validateScopes: true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        run = async (sp, execution) =>
        {
            var user = sp.GetRequiredService<ICurrentUser>();
            if (execution.Job.Id == alice.Id)
            {
                entered.SetResult();
                await release.Task;
            }

            Assert.Equal(execution.Job.Id == alice.Id ? alice.OwnerId : bob.OwnerId, user.User.Id);
            Assert.Equal(user.User.Id, execution.User.Id);
            // Services that still resolve the user from the job's scope see the user the worker opened.
            Assert.Same(sp.GetRequiredService<ITayOsUser>().Features, execution.User.Features);
            return new(Partial, "Done.");
        };
        var handler = JobRegistration.For<DashboardJobPayload>(kind, replaySafe: true);
        using var worker = new JobWorker(new JobSignals(), services.GetRequiredService<IOwnerScopeFactory>(),
            [handler], Options.Create(new JobRunnerOptions()), new FakeTimeProvider(), NullLogger<JobWorker>.Instance,
            Substitute.For<ITransientFailureDetector>());
        var first = worker.ClaimAndRunAsync(default);
        try
        {
            await entered.Task.WaitAsync(Watchdog);
            Assert.True(await worker.ClaimAndRunAsync(default).WaitAsync(Watchdog));
        }
        finally
        {
            release.SetResult();
            Assert.True(await first.WaitAsync(Watchdog));
        }

        await queue.Received(1).FinishAsync(alice, WorkItemStatus.Completed, "Done.", null, Partial, default, default, false);
        await queue.Received(1).FinishAsync(bob, WorkItemStatus.Completed, "Done.", null, Partial, default, default, false);
    }

    [Fact]
    public async Task ClaimBackoffDoublesCapsAndResetsAfterAHealthyClaim()
    {
        await using var test = new Harness(options: new() { PollInterval = TimeSpan.FromSeconds(10) });
        var outage = new NpgsqlException("Synthetic connection loss.", new IOException("Connection reset."));
        test.Claims.ClaimAsync(default).Returns(
            _ => Task.FromException<JobSnapshot?>(new InvalidOperationException("Wrapped claim failure.", outage)),
            _ => Task.FromException<JobSnapshot?>(outage),
            _ => Task.FromException<JobSnapshot?>(outage),
            _ => Task.FromResult<JobSnapshot?>(null),
            _ => Task.FromException<JobSnapshot?>(outage),
            _ => Task.FromResult<JobSnapshot?>(test.Job));

        await AssertBackoffAsync(10);
        await AssertBackoffAsync(20);
        await AssertBackoffAsync(30);
        Assert.False(await test.RunAsync());
        await AssertBackoffAsync(10);
        Assert.True(await test.RunAsync());
        await test.AssertFinishedAsync(WorkItemStatus.Completed, "Done.", null, Partial);

        async Task AssertBackoffAsync(int seconds)
        {
            var claim = test.RunAsync();
            test.Signals.Worker.Pulse();
            test.Time.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromMilliseconds(1));
            Assert.False(claim.IsCompleted);
            test.Time.Advance(TimeSpan.FromMilliseconds(1));
            Assert.True(await claim.WaitAsync(Watchdog));
        }
    }

    [Fact]
    public async Task ShutdownCancelsClaimBackoffWithoutAdvancingTime()
    {
        await using var test = new Harness();
        using var stopping = new CancellationTokenSource();
        test.Claims.ClaimAsync(stopping.Token).ThrowsAsync(new NpgsqlException("Synthetic outage.", new IOException()));

        var claim = test.Worker.ClaimAndRunAsync(stopping.Token);
        Assert.False(claim.IsCompleted);
        await stopping.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => claim.WaitAsync(Watchdog));
        await test.Claims.Received(1).ClaimAsync(stopping.Token);
    }

    [Theory]
    [InlineData(true, 1, WorkItemStatus.Queued, 200, "Temporary problem. Waiting to retry.")]
    [InlineData(true, 2, WorkItemStatus.Queued, 300, "Temporary problem. Waiting to retry.")]
    [InlineData(true, 3, WorkItemStatus.Failed, 0, "Temporary problem. Retry limit reached.")]
    [InlineData(false, 1, WorkItemStatus.Failed, 0, "The outcome is unknown. Reconcile it or create a new preview before trying again.")]
    public async Task TransientFailureRetriesOnlyWhileSafeAndWithinTheAttemptLimit(bool replaySafe, int attempts,
        WorkItemStatus status, int delay, string message)
    {
        await using var test = new Harness(job => job with { ReplaySafe = replaySafe, Attempts = attempts },
            new() { RetryDelay = TimeSpan.FromSeconds(200) },
            async (_, execution, ct) =>
            {
                await execution.ReportAsync(1, 50, "Saved partial progress.", Partial, ct);
                throw new TransientJobException("Temporary problem.", "provider_unavailable");
            });

        await test.RunAsync();

        await test.Queue.Received(1).CheckpointAsync(test.Job, 1, 50, "Saved partial progress.", Partial, Arg.Any<CancellationToken>());
        await test.AssertFinishedAsync(status, message, "provider_unavailable", null, TimeSpan.FromSeconds(delay));
    }

    [Theory]
    [InlineData(true, WorkItemStatus.Reconnect, "github_authorization", "Connect GitHub with a Copilot-enabled account.")]
    [InlineData(false, WorkItemStatus.Failed, "invalid_ai_output", "Copilot returned a result that didn't pass validation.")]
    public async Task AuthenticationAndPermanentFailuresAreActionableAndDoNotRetry(bool authentication, WorkItemStatus status,
        string code, string message)
    {
        await using var test = new Harness(run: (_, _, _) => Task.FromException<JobOutcome>(authentication
            ? new JobReconnectException(message, code)
            : new JobFailedException(code, message)));

        await test.RunAsync();

        await test.AssertFinishedAsync(status, message, code, null);
    }

    [Fact]
    public async Task ResumedJobReceivesTheSavedResultAndSurfacesAPartialFailure()
    {
        var failed = Partial with { FailedSteps = 1 };
        (int Checkpoint, int Progress, JobResult? Result) resumed = default;
        await using var test = new Harness(job => job with { Checkpoint = 1, Progress = 50, Result = "saved" },
            run: (_, execution, _) =>
            {
                resumed = (execution.Checkpoint, execution.Progress, execution.PartialResult);
                return Task.FromResult(new JobOutcome(failed, "One of two sample reads failed."));
            });
        test.Queue.ReadResult(test.Job).Returns(Partial);

        await test.RunAsync();

        Assert.Equal((1, 50, Partial), resumed);
        await test.AssertFinishedAsync(WorkItemStatus.Failed, "One of two sample reads failed.", "partial_failure", failed);
    }

    [Fact]
    public async Task AnUnreadableCheckpointDoesNotRunTheHandlerOrOverwriteItsResult()
    {
        await using var test = new Harness(job => job with { Checkpoint = 1, Progress = 50, Result = "unreadable" });
        test.Queue.ReadResult(test.Job).Throws(new CryptographicException());

        await test.RunAsync();

        await test.Handler.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, default);
        await test.AssertFinishedAsync(WorkItemStatus.Failed, "Job failed.", "handler_failed", null);
    }

    [Fact]
    public async Task ClaimingAJobRecoveredByTheQueueDoesNotInvokeAFinalizerOrHandler()
    {
        await using var test = new Harness(job => job with { Status = WorkItemStatus.Cancelled });

        Assert.True(await test.RunAsync());

        await test.Handler.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, default);
        await test.Queue.DidNotReceiveWithAnyArgs().FinishAsync(default!, default, default!, null, null, default, default);
    }

    [Fact]
    public async Task AKindRegisteredWithoutSessionRecordingDoesNotJournalConversationPrompts()
    {
        var journal = new CopilotSessionJournal(Substitute.For<IOwnerScopeFactory>(), Options.Create(new CopilotOptions()),
            Substitute.For<ITransientFailureDetector>(), NullLogger<CopilotSessionJournal>.Instance);
        await using var test = new Harness(job => job with { Kind = MailJobKinds.TriageInbox }, run: (_, _, _) =>
        {
            Assert.Null(CopilotSessionJournal.Active);
            return Task.FromResult(new JobOutcome(Partial, "Done."));
        }, journal: journal, recordCopilotSessions: false);

        Assert.True(await test.RunAsync());
        await test.AssertFinishedAsync(WorkItemStatus.Completed, "Done.", null, Partial);
    }

    [Theory]
    [InlineData(12, 8, 4, false)]
    [InlineData(30, 2, 2, true)]
    public async Task LeaseChecksUseTheShorterIntervalAndStopTheHandlerWithoutOverwritingPartialResults(
        int leaseSeconds, int pollSeconds, int intervalSeconds, bool renewalThrows)
    {
        var renewal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource<JobOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var test = new Harness(options: new()
        {
            LeaseDuration = TimeSpan.FromSeconds(leaseSeconds), PollInterval = TimeSpan.FromSeconds(pollSeconds)
        }, run: async (_, execution, ct) =>
        {
            await execution.ReportAsync(1, 50, "Saved partial progress.", Partial, ct);
            using var registration = ct.Register(() => stopped.TrySetCanceled(ct));
            return await stopped.Task;
        });
        test.Queue.RenewAsync(test.Job, Arg.Any<CancellationToken>()).Returns(
            _ =>
            {
                renewal.SetResult();
                return Task.FromResult(true);
            },
            _ => renewalThrows ? Task.FromException<bool>(new IOException("Synthetic renewal failure.")) : Task.FromResult(false));

        var run = test.RunAsync();
        var interval = TimeSpan.FromSeconds(intervalSeconds);
        test.Time.Advance(interval - TimeSpan.FromMilliseconds(1));
        await test.Queue.DidNotReceiveWithAnyArgs().RenewAsync(default!, default);
        test.Time.Advance(TimeSpan.FromMilliseconds(1));
        await renewal.Task.WaitAsync(Watchdog);
        Assert.False(stopped.Task.IsCompleted);

        test.Time.Advance(interval);
        await run.WaitAsync(Watchdog);

        Assert.True(stopped.Task.IsCanceled);
        await test.Queue.Received(1).CheckpointAsync(test.Job, 1, 50, "Saved partial progress.", Partial, Arg.Any<CancellationToken>());
        await test.AssertFinishedAsync(WorkItemStatus.Failed, "Job failed.", "handler_failed", null, requireCancellation: true);
        test.Time.Advance(interval);
        await test.Queue.Received(2).RenewAsync(test.Job, Arg.Any<CancellationToken>());
    }

    private static JobSnapshot TestClaim(JobSnapshot job) => job;

    private sealed class Harness : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        public FakeTimeProvider Time { get; } = new();
        public JobSignals Signals { get; } = new();
        public IJobLeaseStore Queue { get; } = Substitute.For<IJobLeaseStore>();
        public IJobClaimStore Claims { get; } = Substitute.For<IJobClaimStore>();
        public IJobHandler<DashboardJobPayload> Handler { get; } = Substitute.For<IJobHandler<DashboardJobPayload>>();
        public JobWorker Worker { get; }
        public JobSnapshot Job { get; }

        public Harness(Func<JobSnapshot, JobSnapshot>? configureJob = null, JobRunnerOptions? options = null,
            Func<DashboardJobPayload, JobContext, CancellationToken, Task<JobOutcome>>? run = null,
            CopilotSessionJournal? journal = null, bool recordCopilotSessions = true)
        {
            var job = new JobSnapshot
            {
                Id = Guid.NewGuid(), OwnerId = Guid.NewGuid(), Kind = MailJobKinds.ClassifyMessages, Attempts = 1, ReplaySafe = true,
                Status = WorkItemStatus.Running, Payload = JsonSerializer.Serialize(new DashboardJobPayload("mail", "Review", null))
            };
            Job = TestClaim(configureJob?.Invoke(job) ?? job);
            Claims.ClaimAsync(default).Returns(Job);
            Queue.CheckpointAsync(Job, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<JobResult>(), Arg.Any<CancellationToken>())
                .Returns(true);
            Handler.RunAsync(Arg.Any<DashboardJobPayload>(), Arg.Any<JobContext>(), Arg.Any<CancellationToken>())
                .Returns(call => run?.Invoke(call.ArgAt<DashboardJobPayload>(0), call.ArgAt<JobContext>(1), call.ArgAt<CancellationToken>(2))
                    ?? Task.FromResult(new JobOutcome(Partial, "Done.")));
            var services = new ServiceCollection().AddScoped(_ => Handler).AddSingleton(Queue).AddSingleton(Claims);
            // The worker opens each job's user through the user features.
            services.AddTayOsUserHost().AddLogging().TryAddSingleton(TimeProvider.System);
            services.AddTaylorOsExecutionScopes();
            _services = services.BuildServiceProvider(validateScopes: true);
            var failures = Substitute.For<ITransientFailureDetector>();
            failures.IsTransient(Arg.Any<Exception>()).Returns(true);
            Worker = new JobWorker(Signals, _services.GetRequiredService<IOwnerScopeFactory>(),
                [JobRegistration.For<DashboardJobPayload>(Job.Kind) with { RecordCopilotSessions = recordCopilotSessions }],
                Options.Create(options ?? new()), Time, NullLogger<JobWorker>.Instance, failures, copilotSessions: journal);
        }

        public Task<bool> RunAsync() => Worker.ClaimAndRunAsync(default);

        public Task AssertFinishedAsync(WorkItemStatus status, string message, string? error, JobResult? result, TimeSpan delay = default,
            bool requireCancellation = false) =>
            Queue.Received(1).FinishAsync(Job, status, message, error, result, delay, default, requireCancellation);

        public async ValueTask DisposeAsync()
        {
            Worker.Dispose();
            await _services.DisposeAsync();
        }
    }

    private sealed class DelegateHandler(IServiceProvider services, Func<IServiceProvider, JobContext, Task<JobOutcome>> run)
        : IJobHandler<DashboardJobPayload>
    {
        public Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobContext execution, CancellationToken ct) =>
            run(services, execution);
    }
}
