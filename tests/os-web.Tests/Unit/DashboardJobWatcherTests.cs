using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NSubstitute;
using TayOs.Components.Pages;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class DashboardJobWatcherTests
{
    private static readonly ITransientFailureDetector TransientFailures = new TransientDatabaseFailureDetector();
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ATransientRefreshFailureKeepsTheLastGoodSnapshot()
    {
        // Arrange
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        var before = Snapshot("before");
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(
            Task.FromResult(before),
            Task.FromException<IReadOnlyList<WorkItemProgress>>(new NpgsqlException("Synthetic failure", new TimeoutException())));
        await using var watcher = new DashboardJobWatcher(NullLogger.Instance, TransientFailures);
        watcher.SetOwner(UserWithJobs(Guid.NewGuid(), orchestrator, CreateChanges()));
        await watcher.RefreshAsync();

        // Act
        await watcher.RefreshAsync();

        // Assert
        Assert.Same(before, watcher.WorkItems);
        Assert.Equal("Job status is temporarily unavailable.", watcher.Error);
    }

    [Fact]
    public async Task ASuccessfulRefreshReplacesTheSnapshotAndClearsTheTransientError()
    {
        // Arrange
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        var recovered = Snapshot("recovered");
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(
            Task.FromException<IReadOnlyList<WorkItemProgress>>(new NpgsqlException("Synthetic failure", new TimeoutException())),
            Task.FromResult(recovered));
        await using var watcher = new DashboardJobWatcher(NullLogger.Instance, TransientFailures);
        watcher.SetOwner(UserWithJobs(Guid.NewGuid(), orchestrator, CreateChanges()));
        await watcher.RefreshAsync();

        // Act
        await watcher.RefreshAsync();

        // Assert
        Assert.Same(recovered, watcher.WorkItems);
        Assert.Null(watcher.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStaleRefreshThatFinishesLateDoesNotReplaceTheCurrentSnapshot(bool fail)
    {
        // Arrange
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        var delayed = new TaskCompletionSource<IReadOnlyList<WorkItemProgress>>();
        var recovered = Snapshot("recovered");
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(delayed.Task, Task.FromResult(recovered));
        await using var watcher = new DashboardJobWatcher(NullLogger.Instance, TransientFailures);
        watcher.SetOwner(UserWithJobs(Guid.NewGuid(), orchestrator, CreateChanges()));
        var stale = watcher.RefreshAsync();
        await watcher.RefreshAsync();

        // Act
        if (fail)
        {
            delayed.SetException(new InvalidOperationException("Obsolete refresh failed."));
        }
        else
        {
            delayed.SetResult(Snapshot("stale"));
        }
        await stale;

        // Assert
        Assert.Same(recovered, watcher.WorkItems);
        Assert.Null(watcher.Error);
    }

    [Fact]
    public async Task AnUnexpectedRefreshFailureIsRethrown()
    {
        // Arrange
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        var unexpected = new InvalidOperationException("Current refresh failed.");
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException<IReadOnlyList<WorkItemProgress>>(unexpected));
        await using var watcher = new DashboardJobWatcher(NullLogger.Instance, TransientFailures);
        watcher.SetOwner(UserWithJobs(Guid.NewGuid(), orchestrator, CreateChanges()));

        // Act
        var error = await Record.ExceptionAsync(watcher.RefreshAsync);

        // Assert
        Assert.Same(unexpected, error);
    }

    [Fact]
    public async Task WatchCatchUpWaitsForTheInitialSnapshotAndRetainsItWhenCatchUpFails()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var initial = new TaskCompletionSource<IReadOnlyList<WorkItemProgress>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed = new TaskCompletionSource<(IReadOnlyList<WorkItemProgress> Items, string? Error)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        var snapshot = Snapshot("initial");
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(initial.Task,
            Task.FromException<IReadOnlyList<WorkItemProgress>>(new NpgsqlException("Synthetic failure", new TimeoutException())));
        await using var watcher = new DashboardJobWatcher(NullLogger.Instance, TransientFailures);
        watcher.SetOwner(UserWithJobs(owner, orchestrator, CreateChanges()));
        var load = watcher.LoadInitialAsync();

        // Act
        watcher.StartWatching(() =>
        {
            changed.SetResult((watcher.WorkItems, watcher.Error));
            return Task.CompletedTask;
        }, UnexpectedError);
        var publishedBeforeInitialRead = changed.Task.IsCompleted;
        initial.SetResult(snapshot);
        await load;
        var published = await changed.Task.WaitAsync(Watchdog);

        // Assert
        Assert.False(publishedBeforeInitialRead);
        Assert.Same(snapshot, published.Items);
        Assert.Equal("Job status is temporarily unavailable.", published.Error);
    }

    [Fact]
    public async Task ReplacingTheOwnerCancelsTheOutstandingRefreshAndClearsTheSnapshot()
    {
        // Arrange
        var late = new TaskCompletionSource<IReadOnlyList<WorkItemProgress>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var previousJobs = Substitute.For<IAgentOrchestratorService>();
        CancellationToken previousToken = default;
        previousJobs.GetAllAsync(Arg.Any<CancellationToken>()).Returns(
            _ => Task.FromResult(Snapshot("previous")),
            call =>
            {
                previousToken = call.Arg<CancellationToken>();
                return late.Task.WaitAsync(previousToken);
            });
        await using var watcher = new DashboardJobWatcher(NullLogger.Instance, TransientFailures);
        watcher.SetOwner(UserWithJobs(Guid.NewGuid(), previousJobs, CreateChanges()));
        await watcher.RefreshAsync();
        var beforeSwitch = watcher.WorkItems;
        var oldRefresh = watcher.RefreshAsync();

        // Act
        watcher.SetOwner(UserWithJobs(Guid.NewGuid(), Substitute.For<IAgentOrchestratorService>(), CreateChanges()));

        // Assert
        await oldRefresh.WaitAsync(Watchdog);
        Assert.NotEmpty(beforeSwitch);
        Assert.True(previousToken.IsCancellationRequested);
        Assert.Empty(watcher.WorkItems);
    }

    [Fact]
    public async Task APreviousOwnersRefreshThatFinishesLateDoesNotReplaceTheCurrentOwnersSnapshot()
    {
        // Arrange
        var late = new TaskCompletionSource<IReadOnlyList<WorkItemProgress>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var changes = CreateChanges();
        var previousJobs = Substitute.For<IAgentOrchestratorService>();
        var currentJobs = Substitute.For<IAgentOrchestratorService>();
        var previousSnapshot = Snapshot("previous");
        var currentSnapshot = Snapshot("current");
        previousJobs.GetAllAsync(Arg.Any<CancellationToken>()).Returns(late.Task);
        currentJobs.GetAllAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(currentSnapshot));
        await using var watcher = new DashboardJobWatcher(NullLogger.Instance, TransientFailures);
        watcher.SetOwner(UserWithJobs(Guid.NewGuid(), previousJobs, changes));
        var oldRefresh = watcher.RefreshAsync();
        watcher.SetOwner(UserWithJobs(Guid.NewGuid(), currentJobs, changes));
        watcher.StartWatching(() => Task.CompletedTask, UnexpectedError);
        var firstCurrentSnapshot = watcher.WorkItems;

        // Act
        late.SetResult(previousSnapshot);
        await oldRefresh;

        // Assert
        Assert.Same(currentSnapshot, firstCurrentSnapshot);
        Assert.Same(currentSnapshot, watcher.WorkItems);
    }

    [Fact]
    public async Task AfterReplacingTheOwnerOnlyTheCurrentOwnersJobChangesWakeTheWatch()
    {
        // Arrange
        var previous = Guid.NewGuid();
        var current = Guid.NewGuid();
        var changes = CreateChanges();
        var previousJobs = Substitute.For<IAgentOrchestratorService>();
        var currentJobs = Substitute.For<IAgentOrchestratorService>();
        var updatedSnapshot = Snapshot("updated");
        previousJobs.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(Snapshot("previous")));
        currentJobs.GetAllAsync(Arg.Any<CancellationToken>()).Returns(
            _ => Task.FromResult(Snapshot("current")),
            _ => Task.FromResult(updatedSnapshot));
        await using var watcher = new DashboardJobWatcher(NullLogger.Instance, TransientFailures);
        watcher.SetOwner(UserWithJobs(previous, previousJobs, changes));
        var oldUpdates = 0;
        watcher.StartWatching(() =>
        {
            Interlocked.Increment(ref oldUpdates);
            return Task.CompletedTask;
        }, UnexpectedError);
        watcher.SetOwner(UserWithJobs(current, currentJobs, changes));
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updates = 0;
        watcher.StartWatching(() =>
        {
            if (Interlocked.Increment(ref updates) == 2)
            {
                signal.SetResult();
            }
            return Task.CompletedTask;
        }, UnexpectedError);

        // Act
        changes.Publish(previous, ChangeTopic.Jobs);
        changes.Publish(current, ChangeTopic.Jobs);
        await signal.Task.WaitAsync(Watchdog);

        // Assert
        Assert.Same(updatedSnapshot, watcher.WorkItems);
        Assert.Equal(1, oldUpdates);
    }

    [Fact]
    public async Task DisposingTheWatcherCancelsThePendingRead()
    {
        // Arrange
        var pending = new TaskCompletionSource<IReadOnlyList<WorkItemProgress>>();
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        CancellationToken token = default;
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(call =>
        {
            token = call.Arg<CancellationToken>();
            return pending.Task.WaitAsync(token);
        });
        var watcher = new DashboardJobWatcher(NullLogger.Instance, TransientFailures);
        watcher.SetOwner(UserWithJobs(Guid.NewGuid(), orchestrator, CreateChanges()));
        watcher.StartWatching(() => throw new InvalidOperationException("A canceled watch must not publish."), UnexpectedError);

        // Act
        await watcher.DisposeAsync().AsTask().WaitAsync(Watchdog);

        // Assert
        Assert.True(token.IsCancellationRequested);
        Assert.Empty(watcher.WorkItems);
    }

    [Fact]
    public async Task ARefreshAfterDisposalSkipsTheRead()
    {
        // Arrange
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(Snapshot("unexpected")));
        var watcher = new DashboardJobWatcher(NullLogger.Instance, TransientFailures);
        watcher.SetOwner(UserWithJobs(Guid.NewGuid(), orchestrator, CreateChanges()));
        await watcher.DisposeAsync().AsTask().WaitAsync(Watchdog);

        // Act
        await watcher.RefreshAsync();

        // Assert
        Assert.Empty(watcher.WorkItems);
        await orchestrator.DidNotReceive().GetAllAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OtherTopicsAndOtherOwnersJobChangesDoNotWakeTheWatch()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var changes = CreateChanges();
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        var reads = 0;
        var unexpectedRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref reads) > 1)
                unexpectedRead.TrySetResult();
            return Task.FromResult(Snapshot("job"));
        });
        await using var watcher = new DashboardJobWatcher(NullLogger.Instance, TransientFailures);
        watcher.SetOwner(UserWithJobs(owner, orchestrator, changes));
        var renders = Channel.CreateUnbounded<IReadOnlyList<WorkItemProgress>>();
        watcher.StartWatching(() => renders.Writer.WriteAsync(watcher.WorkItems).AsTask(), UnexpectedError);
        await renders.Reader.ReadAsync().AsTask().WaitAsync(Watchdog);

        // Act
        // Panes watch their own topics; the dashboard doesn't re-read jobs for them.
        changes.Publish(owner, MailChangeTopics.Inbox());
        changes.Publish(owner, ChangeTopic.Account("personal"));
        changes.Publish(Guid.NewGuid(), ChangeTopic.Jobs);
        // Wakes run asynchronously, so give an unintended refresh time to start before disposal could cancel it.
        var woke = await Task.WhenAny(unexpectedRead.Task, Task.Delay(TimeSpan.FromMilliseconds(250))) == unexpectedRead.Task;

        // Assert
        Assert.False(woke);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task AnUnchangedJobSnapshotIsReadButOnlyAChangedOneRenders()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var changes = CreateChanges();
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        var job = Snapshot("job")[0];
        IReadOnlyList<WorkItemProgress>[] snapshots = [[job], [job with { }], [job with { Status = WorkItemStatus.Running }]];
        var reads = 0;
        var secondRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            var read = Interlocked.Increment(ref reads);
            if (read == 2)
            {
                secondRead.SetResult();
            }
            return Task.FromResult(snapshots[Math.Min(read, snapshots.Length) - 1]);
        });
        await using var watcher = new DashboardJobWatcher(NullLogger.Instance, TransientFailures);
        watcher.SetOwner(UserWithJobs(owner, orchestrator, changes));
        var renders = Channel.CreateUnbounded<IReadOnlyList<WorkItemProgress>>();
        watcher.StartWatching(() => renders.Writer.WriteAsync(watcher.WorkItems).AsTask(), UnexpectedError);
        await renders.Reader.ReadAsync().AsTask().WaitAsync(Watchdog);

        // Act
        changes.Publish(owner, ChangeTopic.Jobs);
        await secondRead.Task.WaitAsync(Watchdog);
        changes.Publish(owner, ChangeTopic.Jobs);
        var rendered = await renders.Reader.ReadAsync().AsTask().WaitAsync(Watchdog);

        // Assert
        Assert.Equal(WorkItemStatus.Running, Assert.Single(rendered).Status);
        Assert.Equal(3, reads);
        Assert.False(renders.Reader.TryRead(out _));
    }

    private static ITayOsUser UserWithJobs(Guid id, IAgentOrchestratorService jobs, OwnerChanges changes)
    {
        var user = TestUsers.Features(id);
        user.Features.Set(jobs);
        user.Features.Set<IUserChanges>(new OwnerUserChanges(id, changes));
        return user;
    }

    private static OwnerChanges CreateChanges() => new(new FakeTimeProvider(), NullLogger<OwnerChanges>.Instance);

    private static Task UnexpectedError(Exception error) => Task.FromException(error);

    private static IReadOnlyList<WorkItemProgress> Snapshot(string id) =>
        [new(id, "test", "Synthetic job", WorkItemStatus.Completed, 100, "Done.", DateTimeOffset.UnixEpoch, [], [])];
}
