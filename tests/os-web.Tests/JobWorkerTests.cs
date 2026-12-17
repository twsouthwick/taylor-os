using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class JobWorkerTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task CompetingClaimsRespectGlobalCapacityAndLaneOrder()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var first = await test.EnqueueAsync("first", "personal");
        var second = await test.EnqueueAsync("second", "personal");
        var otherLane = await test.EnqueueAsync("calendar", "workiq");

        var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => test.Queue.ClaimAsync(default)));
        var claim = Assert.Single(claims.OfType<Job>());
        Assert.Equal(first.Id, claim.Id.ToString());
        Assert.Equal(1, claim.Attempts);

        await using var parallel = test.CreateServices(options => options.MaxConcurrency = 2);
        var queue = parallel.GetRequiredService<PostgresJobQueue>();
        var secondClaim = Assert.IsType<Job>(await queue.ClaimAsync(default));
        Assert.Equal(otherLane.Id, secondClaim.Id.ToString());
        Assert.Null(await queue.ClaimAsync(default));

        Assert.True(await queue.FinishAsync(claim, WorkItemStatus.Completed, "Done.", null, null, TimeSpan.Zero, default));
        Assert.Equal(second.Id, (await queue.ClaimAsync(default))?.Id.ToString());
    }

    [PostgresFact]
    public async Task LockedLaneHeadIsSkippedWithoutOvertakingIt()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var head = await test.EnqueueAsync("head", "personal");
        await test.EnqueueAsync("behind head", "personal");
        var otherLane = await test.EnqueueAsync("different lane", "workiq");

        await using var db = test.Factory.CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM jobs WHERE "Id" = {Guid.Parse(head.Id)} FOR UPDATE""");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal(otherLane.Id, (await test.Queue.ClaimAsync(timeout.Token))?.Id.ToString());
    }

    [PostgresFact]
    public async Task SameAliasAcrossOwnersRunsInSeparateLanesButJobKindsShareAnOwnersLane()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        await using var parallel = test.CreateServices(options => options.MaxConcurrency = 3);
        var queue = parallel.GetRequiredService<PostgresJobQueue>();
        var head = await test.EnqueueAsync("Classify", "personal");
        var next = await test.EnqueueAsync("Sync", "personal", JobKind.SyncInbox);
        var otherOwner = await test.Orchestrator.QueueAsync(test.OtherOwnerId,
            new TabWorkRequest("sync", "mail", "Sync", Kind: JobKind.SyncInbox, ConnectionAlias: "personal"));

        var firstClaim = Assert.IsType<Job>(await queue.ClaimAsync(default));
        Assert.Equal(head.Id, firstClaim.Id.ToString());
        Assert.Equal(otherOwner.Id, (await queue.ClaimAsync(default))?.Id.ToString());
        Assert.Null(await queue.ClaimAsync(default));

        Assert.True(await queue.FinishAsync(firstClaim, WorkItemStatus.Completed, "Done.", null, null, TimeSpan.Zero, default));
        Assert.Equal(next.Id, (await queue.ClaimAsync(default))?.Id.ToString());
    }

    [PostgresFact]
    public async Task QueuePersistsOnlyTheHandlerPayloadNotTheFullRequest()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var item = await test.Orchestrator.QueueAsync(test.OwnerId,
            new TabWorkRequest("preview", "mail", "Review inbox", "Synthetic description",
                Detail: "UI-only detail", Kind: JobKind.BuildCleanupPreview, ConnectionAlias: "personal"));

        var job = await test.ReadJobAsync(item.Id);
        using var document = JsonDocument.Parse(job.Payload);
        Assert.Equal(new[] { "Description", "Source", "Title" },
            document.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(new DashboardJobPayload("mail", "Review inbox", "Synthetic description"),
            document.RootElement.Deserialize<DashboardJobPayload>());
    }

    [PostgresFact]
    public async Task RestartResumesCheckpointInNewScopeAndFencesTheOldLease()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var started = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var before = test.CreateServices(run: async (scopeId, _, execution, ct) =>
        {
            await execution.ReportAsync(1, 50, "First read saved.", Partial, ct);
            started.SetResult(scopeId);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("The first host should have been stopped.");
        });
        var item = await test.EnqueueAsync("restart", "personal");
        var firstWorker = before.GetRequiredService<JobWorker>();
        await firstWorker.StartAsync(default);
        Guid firstScope;
        try
        {
            firstScope = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await firstWorker.StopAsync(default);
        }

        await using var db = test.Factory.CreateDbContext();
        db.SetOwner(test.OwnerId);
        var abandoned = await db.Jobs.AsNoTracking().SingleAsync();
        Assert.Equal(WorkItemStatus.Running, abandoned.Status);
        Assert.Equal(1, abandoned.Checkpoint);
        Assert.Null(await test.Queue.ClaimAsync(default));
        await ExpireAsync(db, abandoned.Id);

        var resumed = new TaskCompletionSource<(Guid Scope, int Checkpoint, JobResult? Result)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var after = test.CreateServices(run: async (scopeId, _, execution, ct) =>
        {
            resumed.SetResult((scopeId, execution.Checkpoint, execution.PartialResult));
            await allowCompletion.Task.WaitAsync(ct);
            return new JobOutcome(Partial with { SuccessfulSteps = 2 }, "Finished after restart.");
        });
        var worker = after.GetRequiredService<JobWorker>();
        await worker.StartAsync(default);
        try
        {
            var recovery = await resumed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotEqual(firstScope, recovery.Scope);
            Assert.Equal(1, recovery.Checkpoint);
            Assert.Equal("Read sample", Assert.Single(recovery.Result!.Summaries).Value);
            Assert.False(await test.Queue.RenewAsync(abandoned, default));
            Assert.False(await test.Queue.CheckpointAsync(abandoned, 2, 80, "Stale progress", Partial, default));
            Assert.False(await test.Queue.FinishAsync(abandoned, WorkItemStatus.Failed, "Stale result", null, null, TimeSpan.Zero, default));
            allowCompletion.SetResult();
            var completed = await test.WaitForAsync(item.Id, WorkItemStatus.Completed);
            Assert.Equal(2, completed.SuccessfulSteps);
            Assert.Equal(2, (await db.Jobs.AsNoTracking().SingleAsync()).Attempts);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [PostgresFact]
    public async Task CancellationPreservesPartialResultsAndDoesNotRunTheNextStep()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var checkpointed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var services = test.CreateServices(run: async (_, _, execution, ct) =>
        {
            await execution.ReportAsync(1, 50, "First read saved.", Partial, ct);
            checkpointed.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                observedCancel.SetResult();
                throw;
            }

            throw new InvalidOperationException("The next step must not run.");
        });
        var running = await test.EnqueueAsync("run", "personal");
        var queued = await test.EnqueueAsync("wait", "personal");
        var worker = services.GetRequiredService<JobWorker>();
        await worker.StartAsync(default);
        try
        {
            await checkpointed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(await test.Orchestrator.CancelAsync(test.OtherOwnerId, running.Id));
            Assert.Null(await test.Orchestrator.GetByIdAsync(test.OtherOwnerId, running.Id));
            Assert.True(await test.Orchestrator.CancelAsync(test.OwnerId, queued.Id));
            Assert.True(await test.Orchestrator.CancelAsync(test.OwnerId, running.Id));
            await observedCancel.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var cancelled = await test.WaitForAsync(running.Id, WorkItemStatus.Cancelled);
            Assert.Equal(50, cancelled.PercentComplete);
            Assert.Equal(1, cancelled.SuccessfulSteps);
            Assert.Single(cancelled.Summaries);
            Assert.Empty(await test.Orchestrator.GetAllAsync(test.OtherOwnerId));
            Assert.Equal(0, (await test.ReadJobAsync(queued.Id)).Attempts);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [PostgresFact]
    public async Task TransientFailureBacksOffAndPartialFailureRemainsVisibleAfterRetry()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var item = await test.EnqueueAsync("transient", "personal");
        var behind = await test.EnqueueAsync("behind", "personal");
        var invocations = 0;
        await using var services = test.CreateServices(o => o.RetryDelay = TimeSpan.FromMinutes(1), async (_, payload, execution, ct) =>
        {
            if (payload.Title == "behind")
            {
                return new JobOutcome(Partial, "Done.");
            }

            if (Interlocked.Increment(ref invocations) == 1)
            {
                await execution.ReportAsync(1, 50, "Saved partial progress.", Partial, ct);
                throw new TransientJobException();
            }

            Assert.Equal(1, execution.Checkpoint);
            return new JobOutcome(execution.PartialResult! with { FailedSteps = 1 }, "One of two sample reads failed.");
        });
        var worker = services.GetRequiredService<JobWorker>();
        await worker.StartAsync(default);
        try
        {
            await test.WaitForAsync(item.Id, WorkItemStatus.Queued, item => item.PercentComplete == 50);
            var delayed = await test.ReadJobAsync(item.Id);
            Assert.True(delayed.AvailableAt - delayed.UpdatedAt >= TimeSpan.FromSeconds(59));
            Assert.Null(await test.Queue.ClaimAsync(default));
            await using var db = test.Factory.CreateDbContext();
            await db.Database.ExecuteSqlAsync($"""UPDATE jobs SET "AvailableAt" = clock_timestamp() WHERE "Id" = {delayed.Id}""");
            var failed = await test.WaitForAsync(item.Id, WorkItemStatus.Failed);
            Assert.Equal(1, failed.SuccessfulSteps);
            Assert.Equal(1, failed.FailedSteps);
            Assert.Equal(2, (await test.ReadJobAsync(item.Id)).Attempts);
            await test.WaitForAsync(behind.Id, WorkItemStatus.Completed);

            Assert.Null(await test.Orchestrator.RetryAsync(test.OtherOwnerId, item.Id));
            var retry = Assert.IsType<WorkItemProgress>(await test.Orchestrator.RetryAsync(test.OwnerId, item.Id));
            Assert.NotEqual(item.Id, retry.Id);
            Assert.Equal(retry.Id, (await test.Orchestrator.RetryAsync(test.OwnerId, item.Id))?.Id);
            Assert.Equal(1, (await test.WaitForAsync(retry.Id, WorkItemStatus.Failed)).SuccessfulSteps);
            var retried = await test.ReadJobAsync(retry.Id);
            Assert.Equal(1, retried.Attempts);
            Assert.Equal(delayed.ExecutionId, retried.ExecutionId);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [PostgresFact]
    public async Task ExpiredUnsafeJobRequiresReconciliationAndIsNotReplayed()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var original = await test.Queue.EnqueueAsync(test.OwnerId, new TabWorkRequest("unsafe", "mail", "Unsafe synthetic job"),
            replaySafe: false, default);
        Assert.Equal(original.Id, (await test.Queue.ClaimAsync(default))?.Id);
        await using var db = test.Factory.CreateDbContext();
        await ExpireAsync(db, original.Id);
        var recovered = Assert.IsType<Job>(await test.Queue.ClaimAsync(default));
        Assert.Equal(WorkItemStatus.Failed, recovered.Status);
        Assert.Equal(1, recovered.Attempts);
        Assert.Contains("Reconcile", recovered.Message);
        Assert.Null(await test.Orchestrator.RetryAsync(test.OwnerId, original.Id.ToString()));
    }

    [PostgresFact]
    public async Task RecoveryHonorsCancellationPersistedBeforeTheWorkerStopped()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var item = await test.EnqueueAsync("cancel before recovery", "personal");
        var claimed = Assert.IsType<Job>(await test.Queue.ClaimAsync(default));
        Assert.True(await test.Queue.CheckpointAsync(claimed, 1, 50, "Saved partial progress.", Partial, default));
        Assert.True(await test.Orchestrator.CancelAsync(test.OwnerId, item.Id));

        await using var db = test.Factory.CreateDbContext();
        await ExpireAsync(db, claimed.Id);
        var recovered = Assert.IsType<Job>(await test.Queue.ClaimAsync(default));
        Assert.Equal(WorkItemStatus.Cancelled, recovered.Status);
        Assert.Equal(1, recovered.Attempts);
        Assert.Equal(1, (await test.WaitForAsync(item.Id, WorkItemStatus.Cancelled)).SuccessfulSteps);
    }

    [PostgresFact]
    public async Task UnreadableSavedResultIsListedButNeverResumed()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var corrupt = await test.EnqueueAsync("corrupt", "personal");
        var healthy = await test.EnqueueAsync("healthy", "workiq");
        var claimed = Assert.IsType<Job>(await test.Queue.ClaimAsync(default));
        Assert.Equal(corrupt.Id, claimed.Id.ToString());
        Assert.True(await test.Queue.CheckpointAsync(claimed, 1, 50, "Saved partial progress.", Partial, default));
        await using var db = test.Factory.CreateDbContext();
        // Simulates a key ring that can no longer decrypt this one saved checkpoint.
        await db.Database.ExecuteSqlAsync($"""UPDATE jobs SET "Result" = '"not-ciphertext"'::jsonb WHERE "Id" = {claimed.Id}""");

        var listed = (await test.Orchestrator.GetAllAsync(test.OwnerId)).ToDictionary(item => item.Id);
        Assert.Equal("Saved partial progress. " + PostgresAgentOrchestrator.UnreadableResultMessage, listed[corrupt.Id].Message);
        Assert.Empty(listed[corrupt.Id].Summaries);
        Assert.Equal(WorkItemStatus.Queued, listed[healthy.Id].Status);

        await ExpireAsync(db, claimed.Id);
        var ran = new System.Collections.Concurrent.ConcurrentBag<string>();
        await using var services = test.CreateServices(run: (_, payload, _, _) =>
        {
            ran.Add(payload.Title);
            return Task.FromResult(new JobOutcome(Partial, "Done."));
        });
        var worker = services.GetRequiredService<JobWorker>();
        await worker.StartAsync(default);
        try
        {
            await test.WaitForAsync(corrupt.Id, WorkItemStatus.Failed);
            await test.WaitForAsync(healthy.Id, WorkItemStatus.Completed);
            Assert.Equal(["healthy"], ran);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [PostgresFact]
    public async Task AuthenticationFailureDoesNotRetryAutomatically()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var item = await test.EnqueueAsync("reconnect", "personal");
        await using var services = test.CreateServices(run: (_, _, _, _) => throw new JobReconnectException());
        var worker = services.GetRequiredService<JobWorker>();
        await worker.StartAsync(default);
        try
        {
            await test.WaitForAsync(item.Id, WorkItemStatus.Reconnect);
            Assert.Equal(1, (await test.ReadJobAsync(item.Id)).Attempts);
            Assert.Null(await test.Queue.ClaimAsync(default));
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [PostgresFact]
    public async Task HandlerFailuresPersistActionableMessagesAndErrorCodes()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var invalid = await test.EnqueueAsync("invalid", "personal");
        var github = await test.EnqueueAsync("github", "personal");
        await using var services = test.CreateServices(run: (_, payload, _, _) =>
        {
            if (payload.Title == "invalid")
            {
                throw new JobFailedException("invalid_ai_output", "Copilot returned a result that didn't pass validation.");
            }

            throw new JobReconnectException("Connect GitHub with a Copilot-enabled account.", "github_authorization");
        });
        var worker = services.GetRequiredService<JobWorker>();
        await worker.StartAsync(default);
        try
        {
            var failed = await test.WaitForAsync(invalid.Id, WorkItemStatus.Failed);
            Assert.Equal("Copilot returned a result that didn't pass validation.", failed.Message);
            Assert.Equal("invalid_ai_output", (await test.ReadJobAsync(invalid.Id)).Error);
            var reconnect = await test.WaitForAsync(github.Id, WorkItemStatus.Reconnect);
            Assert.Equal("Connect GitHub with a Copilot-enabled account.", reconnect.Message);
            Assert.Equal("github_authorization", (await test.ReadJobAsync(github.Id)).Error);
            Assert.Equal(1, (await test.ReadJobAsync(invalid.Id)).Attempts);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [PostgresFact]
    public async Task ConfirmationRequiresAnOwnedCompletedPreviewAndQueuesOnlyOneDryRun()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var preview = await test.EnqueueAsync("preview", "personal", JobKind.BuildCleanupPreview);
        var confirm = new TabWorkRequest("confirmed", "mail", "Simulate cleanup", Kind: JobKind.ApplyCleanupPlan,
            ConnectionAlias: "workiq", PreviewJobId: Guid.Parse(preview.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Orchestrator.QueueAsync(test.OwnerId, confirm));
        await using var services = test.CreateServices();
        var worker = services.GetRequiredService<JobWorker>();
        await worker.StartAsync(default);
        try
        {
            var completed = await test.WaitForAsync(preview.Id, WorkItemStatus.Completed);
            Assert.Single(completed.Recommendations);
            await Assert.ThrowsAsync<InvalidOperationException>(() => test.Orchestrator.QueueAsync(test.OtherOwnerId, confirm));
            var duplicates = await Task.WhenAll(test.Orchestrator.QueueAsync(test.OwnerId, confirm),
                test.Orchestrator.QueueAsync(test.OwnerId, confirm with { Id = "repeat" }));
            Assert.Equal(duplicates[0].Id, duplicates[1].Id);
            var dryRun = await test.WaitForAsync(duplicates[0].Id, WorkItemStatus.Completed);
            Assert.Equal("personal", dryRun.ConnectionAlias);
            Assert.Contains("no mailbox changes", Assert.Single(dryRun.Summaries).Value);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    private static readonly JobResult Partial = new([new("sample", "Read", "Read sample")], [], 1, 0);

    [PostgresFact]
    public async Task WrappedTransientClaimFailureBacksOffAndWorkerLaterRunsTheJob()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var outage = new ClaimOutageInterceptor(failures: 6);
        var factory = test.CreateFactory(outage);
        var item = await test.EnqueueAsync("after outage", "personal");
        await using var services = test.CreateServices(run: (_, _, _, _) => Task.FromResult(new JobOutcome(Partial, "Done.")),
            factory: factory);

        // Depending on the EF provider version and retry configuration, the claim surfaces either the raw
        // provider failure or an execution-strategy wrapper; the interceptor alternates between both shapes.
        var wrapped = await Assert.ThrowsAsync<InvalidOperationException>(
            () => services.GetRequiredService<PostgresJobQueue>().ClaimAsync(default));
        Assert.IsAssignableFrom<Npgsql.NpgsqlException>(wrapped.InnerException);
        await Assert.ThrowsAsync<Npgsql.NpgsqlException>(
            () => services.GetRequiredService<PostgresJobQueue>().ClaimAsync(default));

        var worker = services.GetRequiredService<JobWorker>();
        await worker.StartAsync(default);
        try
        {
            var completed = await test.WaitForAsync(item.Id, WorkItemStatus.Completed);
            Assert.Equal(1, completed.SuccessfulSteps);
            Assert.Equal(0, outage.Remaining);
            Assert.False(worker.ExecuteTask!.IsCompleted);
            Assert.Equal(1, (await test.ReadJobAsync(item.Id)).Attempts);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    private sealed class ClaimOutageInterceptor(int failures) : DbCommandInterceptor
    {
        private int _remaining = failures;
        private int _thrown;
        public int Remaining => Math.Max(0, Volatile.Read(ref _remaining));

        public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData,
            InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("SKIP LOCKED", StringComparison.Ordinal) && Interlocked.Decrement(ref _remaining) >= 0)
            {
                var failure = new Npgsql.NpgsqlException("Simulated connection loss.", new IOException("Connection reset."));
                if (Interlocked.Increment(ref _thrown) % 2 == 1)
                {
                    throw new InvalidOperationException(
                        "An exception has been raised that is likely due to a transient failure.", failure);
                }
                throw failure;
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static Task ExpireAsync(TayOsDbContext db, Guid id) =>
        db.Database.ExecuteSqlAsync($"""UPDATE jobs SET "LeaseUntil" = clock_timestamp() WHERE "Id" = {id}""");

    private sealed class JobTest(PostgresTestDatabase database) : IAsyncDisposable
    {
        private ServiceProvider _services = null!;
        private readonly ProtectedCache _cache = new(new EphemeralDataProtectionProvider());
        public Guid OwnerId { get; } = Guid.NewGuid();
        public Guid OtherOwnerId { get; } = Guid.NewGuid();
        public IDbContextFactory<TayOsDbContext> Factory { get; } = database.CreateContextFactory();
        public IDbContextFactory<TayOsDbContext> CreateFactory(params IInterceptor[] interceptors) =>
            database.CreateContextFactory(interceptors);
        public PostgresJobQueue Queue => _services.GetRequiredService<PostgresJobQueue>();
        public IAgentOrchestratorService Orchestrator => _services.GetRequiredService<IAgentOrchestratorService>();

        public static async Task<JobTest> CreateAsync(PostgresFixture postgres)
        {
            var test = new JobTest(await postgres.CreateAppMigratedAsync());
            try
            {
                await test.SeedAsync(test.OwnerId);
                await test.SeedAsync(test.OtherOwnerId);
                test._services = test.CreateServices();
                return test;
            }
            catch
            {
                await test.DisposeAsync();
                throw;
            }
        }

        public ServiceProvider CreateServices(Action<JobRunnerOptions>? configure = null,
            Func<Guid, DashboardJobPayload, JobExecution, CancellationToken, Task<JobOutcome>>? run = null,
            IDbContextFactory<TayOsDbContext>? factory = null)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.Configure<JobRunnerOptions>(options =>
            {
                options.PollInterval = TimeSpan.FromMilliseconds(50);
                options.LeaseDuration = TimeSpan.FromSeconds(10);
                configure?.Invoke(options);
            });
            services.AddSingleton(factory ?? Factory);
            services.AddSingleton<OwnerScopedDbContextFactory>();
            services.AddSingleton<JobSignals>();
            services.AddSingleton<PostgresJobQueue>();
            services.AddSingleton<IJobQueue>(provider => provider.GetRequiredService<PostgresJobQueue>());
            services.AddSingleton(_cache);
            services.AddSingleton<IAgentOrchestratorService, PostgresAgentOrchestrator>();
            services.AddSingleton<JobWorker>();
            foreach (var kind in Enum.GetValues<JobKind>())
            {
                services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload>(kind, replaySafe: true));
            }
            if (run is null)
            {
                services.AddScoped<IJobHandler<DashboardJobPayload>, SyntheticDashboardJobHandler>();
            }
            else
            {
                services.AddScoped<IJobHandler<DashboardJobPayload>>(_ => new TestHandler(run));
            }
            return services.BuildServiceProvider(validateScopes: true);
        }

        public Task<WorkItemProgress> EnqueueAsync(string title, string alias, JobKind kind = JobKind.ClassifyMessages) =>
            Orchestrator.QueueAsync(OwnerId, new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail", title,
                Kind: kind, ConnectionAlias: alias));

        public async Task<Job> ReadJobAsync(string id)
        {
            await using var db = Factory.CreateDbContext();
            db.SetOwner(OwnerId);
            return await db.Jobs.SingleAsync(job => job.Id == Guid.Parse(id));
        }

        public async Task<WorkItemProgress> WaitForAsync(string id, WorkItemStatus status, Func<WorkItemProgress, bool>? predicate = null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (true)
            {
                var item = await Orchestrator.GetByIdAsync(OwnerId, id, timeout.Token);
                if (item?.Status == status && (predicate is null || predicate(item)))
                {
                    return item;
                }
                await Task.Delay(50, timeout.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_services is not null)
            {
                await _services.DisposeAsync();
            }
            await database.DisposeAsync();
        }

        private async Task SeedAsync(Guid ownerId)
        {
            await using var db = Factory.CreateDbContext();
            db.SetOwner(ownerId);
            db.Owners.Add(new OwnerRecord { Id = ownerId, CreatedAtUtc = DateTimeOffset.UtcNow });
            db.MailboxAccounts.AddRange(new[] { "personal", "workiq" }.Select(alias => new MailboxAccount
            {
                OwnerId = ownerId, Alias = alias, Provider = "synthetic", CreatedAtUtc = DateTimeOffset.UtcNow
            }));
            await db.SaveChangesAsync();
        }

        private sealed class TestHandler(Func<Guid, DashboardJobPayload, JobExecution, CancellationToken, Task<JobOutcome>> run)
            : IJobHandler<DashboardJobPayload>
        {
            private readonly Guid _scopeId = Guid.NewGuid();
            public Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken ct) =>
                run(_scopeId, payload, execution, ct);
        }
    }
}
