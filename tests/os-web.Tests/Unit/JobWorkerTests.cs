using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NSubstitute;
using TayOs.Accounts;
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
    public async Task OverlappingJobsAreClaimedAsTheSystemAndEachRunsAsItsOwnOpenedUser()
    {
        // Arrange
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var users = new ConcurrentDictionary<Guid, (Guid UserId, bool ScopeHasNoUser)>();
        Guid? first = null;
        await using var test = new Harness(run: async (_, execution, services, _) =>
        {
            if (execution.Job.Id == first)
            {
                entered.SetResult();
                await release.Task;
            }
            users[execution.Job.Id] = (execution.User.Id, services.GetService<ITayOsUser>() is null);
            return new(Partial, "Done.");
        });
        var alice = test.Job;
        var bob = test.Store.Add(alice with { Id = Guid.NewGuid(), OwnerId = Guid.NewGuid() });
        first = alice.Id;
        var running = test.RunAsync();
        await entered.Task.WaitAsync(Watchdog);

        // Act
        var claimedWhileRunning = await test.RunAsync().WaitAsync(Watchdog);
        release.SetResult();
        await running.WaitAsync(Watchdog);

        // Assert
        Assert.True(claimedWhileRunning);
        Assert.Equal((alice.OwnerId, true), users[alice.Id]);
        Assert.Equal((bob.OwnerId, true), users[bob.Id]);
        Assert.Equal(new Finished(WorkItemStatus.Completed, "Done.", null, Partial), test.Store.Final(alice.Id));
        Assert.Equal(new Finished(WorkItemStatus.Completed, "Done.", null, Partial), test.Store.Final(bob.Id));
        Assert.True(test.Store.ResolvedAsSystem);
    }

    [Fact]
    public async Task AJobForAnUnreadableAccountRequiresReconnectWithoutRunningItsHandler()
    {
        // Arrange
        const string alias = "saved-account";
        var account = Substitute.For<IConnectedAccount>();
        account.Alias.Returns(alias);
        account.Features.Returns(new FeatureCollection { [typeof(AccountGrantUnreadable)] = new AccountGrantUnreadable(ConnectedAccountAccess.MailRead) });
        await using var test = new Harness(job => job with { ConnectionAlias = alias }, account: account);

        // Act
        await test.RunAsync();

        // Assert
        Assert.Equal(0, test.Handler.Runs);
        Assert.Equal(new Finished(WorkItemStatus.Reconnect,
            "Reconnect required. Reconnect this account in Connections before retrying.", "reconnect", null), test.Store.Final(test.Job.Id));
    }

    [Fact]
    public async Task ClaimBackoffDoublesCapsAndResetsAfterAHealthyClaim()
    {
        // Arrange
        await using var test = new Harness(options: new() { PollInterval = TimeSpan.FromSeconds(10) }, enqueue: false);
        var outage = new NpgsqlException("Synthetic connection loss.", new IOException("Connection reset."));
        test.Store.FailClaims(new InvalidOperationException("Wrapped claim failure.", outage), outage, outage);
        var waits = new List<bool>();

        // Act
        waits.Add(await WaitsForBackoffAsync(10));
        waits.Add(await WaitsForBackoffAsync(20));
        waits.Add(await WaitsForBackoffAsync(30));
        var emptyClaim = await test.RunAsync();
        test.Store.FailClaims(outage);
        waits.Add(await WaitsForBackoffAsync(10));
        test.Store.Add(test.Job);
        var claimed = await test.RunAsync();

        // Assert
        Assert.Equal([true, true, true, true], waits);
        Assert.False(emptyClaim);
        Assert.True(claimed);
        Assert.Equal(new Finished(WorkItemStatus.Completed, "Done.", null, Partial), test.Store.Final(test.Job.Id));

        async Task<bool> WaitsForBackoffAsync(int seconds)
        {
            var claim = test.RunAsync();
            test.Signals.Worker.Pulse();
            test.Time.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromMilliseconds(1));
            var early = claim.IsCompleted;
            test.Time.Advance(TimeSpan.FromMilliseconds(1));
            return !early && await claim.WaitAsync(Watchdog);
        }
    }

    [Fact]
    public async Task ShutdownCancelsClaimBackoffWithoutAdvancingTime()
    {
        // Arrange
        await using var test = new Harness();
        test.Store.FailClaims(new NpgsqlException("Synthetic outage.", new IOException()));
        using var stopping = new CancellationTokenSource();
        var claim = test.Worker.ClaimAndRunAsync(stopping.Token);

        // Act
        await stopping.CancelAsync();

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => claim.WaitAsync(Watchdog));
        Assert.Null(test.Store.Final(test.Job.Id));
    }

    [Theory]
    [InlineData(true, 1, WorkItemStatus.Queued, 200, "Temporary problem. Waiting to retry.")]
    [InlineData(true, 2, WorkItemStatus.Queued, 300, "Temporary problem. Waiting to retry.")]
    [InlineData(true, 3, WorkItemStatus.Failed, 0, "Temporary problem. Retry limit reached.")]
    [InlineData(false, 1, WorkItemStatus.Failed, 0, "The outcome is unknown. Reconcile it or create a new preview before trying again.")]
    public async Task TransientFailureRetriesOnlyWhileSafeAndWithinTheAttemptLimit(bool replaySafe, int attempts,
        WorkItemStatus status, int delay, string message)
    {
        // Arrange
        await using var test = new Harness(job => job with { ReplaySafe = replaySafe, Attempts = attempts },
            new() { RetryDelay = TimeSpan.FromSeconds(200) },
            async (_, execution, _, ct) =>
            {
                await execution.ReportAsync(1, 50, "Saved partial progress.", Partial, ct);
                throw new TransientJobException("Temporary problem.", "provider_unavailable");
            });

        // Act
        await test.RunAsync();

        // Assert
        Assert.Equal(new Checkpoint(1, 50, "Saved partial progress.", Partial), test.Store.LastCheckpoint(test.Job.Id));
        Assert.Equal(new Finished(status, message, "provider_unavailable", null, TimeSpan.FromSeconds(delay)),
            test.Store.Final(test.Job.Id));
    }

    [Theory]
    [InlineData(true, WorkItemStatus.Reconnect, "github_authorization", "Connect GitHub with a Copilot-enabled account.")]
    [InlineData(false, WorkItemStatus.Failed, "invalid_ai_output", "Copilot returned a result that didn't pass validation.")]
    public async Task AuthenticationAndPermanentFailuresAreActionableAndDoNotRetry(bool authentication, WorkItemStatus status,
        string code, string message)
    {
        // Arrange
        await using var test = new Harness(run: (_, _, _, _) => Task.FromException<JobOutcome>(authentication
            ? new JobReconnectException(message, code)
            : new JobFailedException(code, message)));

        // Act
        await test.RunAsync();

        // Assert
        Assert.Equal(new Finished(status, message, code, null), test.Store.Final(test.Job.Id));
    }

    [Fact]
    public async Task AResumedJobReceivesTheSavedResultAndSurfacesAPartialFailure()
    {
        // Arrange
        var failed = Partial with { FailedSteps = 1 };
        (int Checkpoint, int Progress, JobResult? Result) resumed = default;
        await using var test = new Harness(job => job with { Checkpoint = 1, Progress = 50, Result = "saved" },
            run: (_, execution, _, _) =>
            {
                resumed = (execution.Checkpoint, execution.Progress, execution.PartialResult);
                return Task.FromResult(new JobOutcome(failed, "One of two sample reads failed."));
            });
        test.Store.SavedResult = _ => Partial;

        // Act
        await test.RunAsync();

        // Assert
        Assert.Equal((1, 50, Partial), resumed);
        Assert.Equal(new Finished(WorkItemStatus.Failed, "One of two sample reads failed.", "partial_failure", failed),
            test.Store.Final(test.Job.Id));
    }

    [Fact]
    public async Task AnUnreadableCheckpointDoesNotRunTheHandlerOrOverwriteItsResult()
    {
        // Arrange
        await using var test = new Harness(job => job with { Checkpoint = 1, Progress = 50, Result = "unreadable" });
        test.Store.SavedResult = _ => throw new CryptographicException();

        // Act
        await test.RunAsync();

        // Assert
        Assert.Equal(0, test.Handler.Runs);
        Assert.Equal(new Finished(WorkItemStatus.Failed, "Job failed.", "handler_failed", null), test.Store.Final(test.Job.Id));
    }

    [Fact]
    public async Task ClaimingAJobRecoveredByTheQueueRunsNoHandlerAndLeavesItsOutcome()
    {
        // Arrange
        await using var test = new Harness(job => job with { Status = WorkItemStatus.Cancelled });

        // Act
        var claimed = await test.RunAsync();

        // Assert
        Assert.True(claimed);
        Assert.Equal(0, test.Handler.Runs);
        Assert.Null(test.Store.Final(test.Job.Id));
    }

    [Fact]
    public async Task AKindRegisteredWithoutSessionRecordingDoesNotJournalConversationPrompts()
    {
        // Arrange
        var journal = new CopilotSessionJournal(Substitute.For<IOwnerScopeFactory>(), Options.Create(new CopilotOptions()),
            Substitute.For<ITransientFailureDetector>(), NullLogger<CopilotSessionJournal>.Instance);
        var journaled = true;
        await using var test = new Harness(job => job with { Kind = MailJobKinds.TriageInbox }, run: (_, _, _, _) =>
        {
            journaled = CopilotSessionJournal.Active is not null;
            return Task.FromResult(new JobOutcome(Partial, "Done."));
        }, journal: journal, recordCopilotSessions: false);

        // Act
        await test.RunAsync();

        // Assert
        Assert.False(journaled);
        Assert.Equal(new Finished(WorkItemStatus.Completed, "Done.", null, Partial), test.Store.Final(test.Job.Id));
    }

    [Theory]
    [InlineData(12, 8, 4, false)]
    [InlineData(30, 2, 2, true)]
    public async Task LeaseChecksUseTheShorterIntervalAndStopTheHandlerWithoutOverwritingPartialResults(
        int leaseSeconds, int pollSeconds, int intervalSeconds, bool renewalThrows)
    {
        // Arrange
        var stopped = new TaskCompletionSource<JobOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var test = new Harness(options: new()
        {
            LeaseDuration = TimeSpan.FromSeconds(leaseSeconds), PollInterval = TimeSpan.FromSeconds(pollSeconds)
        }, run: async (_, execution, _, ct) =>
        {
            await execution.ReportAsync(1, 50, "Saved partial progress.", Partial, ct);
            using var registration = ct.Register(() => stopped.TrySetCanceled(ct));
            return await stopped.Task;
        });
        test.Store.Renew = renewal => renewal == 1 ? Task.FromResult(true)
            : renewalThrows ? Task.FromException<bool>(new IOException("Synthetic renewal failure.")) : Task.FromResult(false);
        var interval = TimeSpan.FromSeconds(intervalSeconds);
        var run = test.RunAsync();

        // Act
        test.Time.Advance(interval - TimeSpan.FromMilliseconds(1));
        var renewalsBeforeInterval = test.Store.Renewals;
        test.Time.Advance(TimeSpan.FromMilliseconds(1));
        await test.Store.WaitForRenewalsAsync(1).WaitAsync(Watchdog);
        var stoppedAfterFirstRenewal = stopped.Task.IsCompleted;
        test.Time.Advance(interval);
        await run.WaitAsync(Watchdog);
        test.Time.Advance(interval);

        // Assert
        Assert.Equal(0, renewalsBeforeInterval);
        Assert.False(stoppedAfterFirstRenewal);
        Assert.True(stopped.Task.IsCanceled);
        Assert.Equal(new Checkpoint(1, 50, "Saved partial progress.", Partial), test.Store.LastCheckpoint(test.Job.Id));
        Assert.Equal(new Finished(WorkItemStatus.Failed, "Job failed.", "handler_failed", null, RequireCancellation: true),
            test.Store.Final(test.Job.Id));
        Assert.Equal(2, test.Store.Renewals);
    }

    private sealed record Checkpoint(int Step, int Progress, string Message, JobResult Result);

    private sealed record Finished(WorkItemStatus Status, string Message, string? Error, JobResult? Result,
        TimeSpan Delay = default, bool RequireCancellation = false);

    /// <summary>
    /// Claims queued jobs in order and keeps each one's checkpoint and outcome, so tests assert the job's state rather than
    /// the worker's calls. It models no lanes, capacity or lease expiry; those stay on PostgreSQL.
    /// </summary>
    private sealed class InMemoryJobStore : IJobClaimStore, IJobLeaseStore
    {
        private readonly Lock _gate = new();
        private readonly Queue<JobSnapshot> _queued = new();
        private readonly Queue<Exception> _claimFailures = new();
        private readonly Dictionary<Guid, Checkpoint> _checkpoints = [];
        private readonly Dictionary<Guid, Finished> _finished = [];
        private readonly SemaphoreSlim _renewed = new(0);
        private int _renewals;

        public Func<JobSnapshot, JobResult?> SavedResult { get; set; } = _ => null;
        public Func<int, Task<bool>> Renew { get; set; } = _ => Task.FromResult(true);
        public bool ResolvedAsSystem { get; private set; } = true;
        public int Renewals => Volatile.Read(ref _renewals);

        public JobSnapshot Add(JobSnapshot job)
        {
            lock (_gate)
                _queued.Enqueue(job);
            return job;
        }

        public void FailClaims(params Exception[] failures)
        {
            lock (_gate)
                foreach (var failure in failures)
                    _claimFailures.Enqueue(failure);
        }

        public InMemoryJobStore ResolvedIn(IServiceProvider services)
        {
            if (services.GetService<ITayOsUser>() is not null)
                ResolvedAsSystem = false;
            return this;
        }

        public Checkpoint? LastCheckpoint(Guid id)
        {
            lock (_gate)
                return _checkpoints.GetValueOrDefault(id);
        }

        public Finished? Final(Guid id)
        {
            lock (_gate)
                return _finished.GetValueOrDefault(id);
        }

        public async Task WaitForRenewalsAsync(int count)
        {
            while (Renewals < count)
                await _renewed.WaitAsync();
        }

        public Task<JobSnapshot?> ClaimAsync(CancellationToken ct)
        {
            lock (_gate)
            {
                if (_claimFailures.TryDequeue(out var failure))
                    return Task.FromException<JobSnapshot?>(failure);
                return Task.FromResult(_queued.TryDequeue(out var job) ? job : null);
            }
        }

        public async Task<bool> RenewAsync(JobSnapshot job, CancellationToken ct)
        {
            try
            {
                return await Renew(Interlocked.Increment(ref _renewals));
            }
            finally
            {
                _renewed.Release();
            }
        }

        public Task<bool> IsCancellationRequestedAsync(JobSnapshot job, CancellationToken ct) => Task.FromResult(false);

        public Task<bool> CheckpointAsync(JobSnapshot job, int checkpoint, int progress, string message, JobResult result,
            CancellationToken ct)
        {
            lock (_gate)
                _checkpoints[job.Id] = new(checkpoint, progress, message, result);
            return Task.FromResult(true);
        }

        public bool PreservesWriteReceipts(JobKind kind) => false;

        public Task<bool> CheckpointWriteReceiptAsync(JobSnapshot job, int checkpoint, int progress, string message,
            JobResult result, CancellationToken ct) => CheckpointAsync(job, checkpoint, progress, message, result, ct);

        public Task<bool> FinishAsync(JobSnapshot job, WorkItemStatus status, string message, string? error, JobResult? result,
            TimeSpan delay, CancellationToken ct, bool requireCancellation = false)
        {
            lock (_gate)
                return Task.FromResult(_finished.TryAdd(job.Id, new(status, message, error, result, delay, requireCancellation)));
        }

        public JobResult? ReadResult(JobSnapshot job) => SavedResult(job);
    }

    private sealed class HandlerRuns
    {
        private int _runs;
        public int Runs => Volatile.Read(ref _runs);
        public void Record() => Interlocked.Increment(ref _runs);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        public FakeTimeProvider Time { get; } = new();
        public JobSignals Signals { get; } = new();
        public InMemoryJobStore Store { get; } = new();
        public HandlerRuns Handler { get; } = new();
        public JobWorker Worker { get; }
        public JobSnapshot Job { get; }

        public Harness(Func<JobSnapshot, JobSnapshot>? configureJob = null, JobRunnerOptions? options = null,
            Func<DashboardJobPayload, JobContext, IServiceProvider, CancellationToken, Task<JobOutcome>>? run = null,
            CopilotSessionJournal? journal = null, bool recordCopilotSessions = true, bool enqueue = true,
            IConnectedAccount? account = null)
        {
            var job = new JobSnapshot
            {
                Id = Guid.NewGuid(), OwnerId = Guid.NewGuid(), Kind = MailJobKinds.ClassifyMessages, Attempts = 1, ReplaySafe = true,
                Status = WorkItemStatus.Running, Payload = JsonSerializer.Serialize(new DashboardJobPayload("mail", "Review", null))
            };
            Job = configureJob?.Invoke(job) ?? job;
            if (enqueue)
                Store.Add(Job);
            var host = Host.CreateEmptyApplicationBuilder(null);
            var services = host.Services
                .AddScoped<IJobHandler<DashboardJobPayload>>(sp => new CountingHandler(Handler, run, sp))
                .AddJob<DashboardJobPayload, IJobHandler<DashboardJobPayload>>(Job.Kind)
                .AddScoped<IJobClaimStore>(sp => Store.ResolvedIn(sp))
                .AddScoped<IJobLeaseStore>(sp => Store.ResolvedIn(sp));
            // The worker opens each job's user through the user features.
            services.AddTayOsUserHost().AddLogging().TryAddSingleton(TimeProvider.System);
            services.AddTaylorOsExecutionScopes();
            if (account is not null)
            {
                services.AddSingleton(account);
                host.TayOs.AddFeatureProvider<IUserFeatureContext, JobAccountLink>();
            }
            _services = services.BuildServiceProvider(validateScopes: true);
            var failures = Substitute.For<ITransientFailureDetector>();
            failures.IsTransient(Arg.Any<Exception>()).Returns(true);
            var runnerOptions = Options.Create(options ?? new());
            var cycle = new JobDispatchCycle(Signals, _services.GetRequiredService<IOwnerScopeFactory>(),
                [JobRegistration.For<DashboardJobPayload>(Job.Kind) with
                    { RecordCopilotSessions = recordCopilotSessions, Connection = JobConnection.Required }],
                runnerOptions, NullLogger<JobDispatchCycle>.Instance, Time, copilotSessions: journal);
            Worker = new JobWorker(cycle, Signals, runnerOptions, Time, NullLogger<JobWorker>.Instance, failures);
        }

        private sealed class JobAccountLink(IConnectedAccount account) : IFeatureProvider<IUserFeatureContext>
        {
            public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
            {
                context.Host.Features.SetKeyed(account.Alias, account);
                return next();
            }
        }

        public Task<bool> RunAsync() => Worker.ClaimAndRunAsync(default);

        public async ValueTask DisposeAsync()
        {
            Worker.Dispose();
            await _services.DisposeAsync();
        }
    }

    private sealed class CountingHandler(HandlerRuns runs,
        Func<DashboardJobPayload, JobContext, IServiceProvider, CancellationToken, Task<JobOutcome>>? run, IServiceProvider services)
        : IJobHandler<DashboardJobPayload>
    {
        public Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobContext execution, CancellationToken ct)
        {
            runs.Record();
            return run?.Invoke(payload, execution, services, ct) ?? Task.FromResult(new JobOutcome(Partial, "Done."));
        }
    }
}
