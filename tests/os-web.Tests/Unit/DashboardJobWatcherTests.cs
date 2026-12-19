using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NSubstitute;
using TayOs.Components.Pages;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class DashboardJobWatcherTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshKeepsLastGoodSnapshotOnFailureAndDiscardsStaleReads(bool fail)
    {
        var owner = Guid.NewGuid();
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        var delayed = new TaskCompletionSource<IReadOnlyList<WorkItemProgress>>();
        var before = Snapshot("before");
        var recovered = Snapshot("recovered");
        var unexpected = new InvalidOperationException("Current refresh failed.");
        orchestrator.GetAllAsync(owner, Arg.Any<CancellationToken>()).Returns(
            Task.FromResult(before),
            delayed.Task,
            Task.FromException<IReadOnlyList<WorkItemProgress>>(new NpgsqlException("Synthetic failure", new TimeoutException())),
            Task.FromResult(recovered),
            Task.FromException<IReadOnlyList<WorkItemProgress>>(unexpected));
        await using var watcher = new DashboardJobWatcher(orchestrator, CreateChanges(), NullLogger.Instance);
        watcher.SetOwner(owner);
        await watcher.RefreshAsync();

        var stale = watcher.RefreshAsync();
        await watcher.RefreshAsync();
        Assert.Same(before, watcher.WorkItems);
        Assert.Equal("Job status is temporarily unavailable.", watcher.Error);

        await watcher.RefreshAsync();
        if (fail)
        {
            delayed.SetException(new InvalidOperationException("Obsolete refresh failed."));
        }
        else
        {
            delayed.SetResult(Snapshot("stale"));
        }
        await stale;
        Assert.Same(recovered, watcher.WorkItems);
        Assert.Null(watcher.Error);
        Assert.Same(unexpected, await Assert.ThrowsAsync<InvalidOperationException>(watcher.RefreshAsync));
    }

    [Fact]
    public async Task WatchCatchUpWaitsForTheInitialSnapshotAndRetainsItWhenCatchUpFails()
    {
        var owner = Guid.NewGuid();
        var initial = new TaskCompletionSource<IReadOnlyList<WorkItemProgress>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        var snapshot = Snapshot("initial");
        orchestrator.GetAllAsync(owner, Arg.Any<CancellationToken>()).Returns(initial.Task,
            Task.FromException<IReadOnlyList<WorkItemProgress>>(new NpgsqlException("Synthetic failure", new TimeoutException())));
        await using var watcher = new DashboardJobWatcher(orchestrator, CreateChanges(), NullLogger.Instance);
        watcher.SetOwner(owner);
        var load = watcher.LoadInitialAsync();
        watcher.StartWatching(() =>
        {
            changed.SetResult();
            return Task.CompletedTask;
        }, UnexpectedError);

        await orchestrator.Received(1).GetAllAsync(owner, Arg.Any<CancellationToken>());
        initial.SetResult(snapshot);
        await load;
        await changed.Task.WaitAsync(Watchdog);
        Assert.Same(snapshot, watcher.WorkItems);
        Assert.Equal("Job status is temporarily unavailable.", watcher.Error);
    }

    [Fact]
    public async Task ReplacingTheOwnerCancelsTheOldWatchAndRejectsAnOutstandingRefresh()
    {
        var previous = Guid.NewGuid();
        var current = Guid.NewGuid();
        var late = new TaskCompletionSource<IReadOnlyList<WorkItemProgress>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var changes = CreateChanges();
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        var previousSnapshot = Snapshot("previous");
        var currentSnapshot = Snapshot("current");
        CancellationToken previousToken = default;
        orchestrator.GetAllAsync(previous, Arg.Any<CancellationToken>()).Returns(
            _ => Task.FromResult(previousSnapshot),
            call =>
            {
                previousToken = call.Arg<CancellationToken>();
                return late.Task;
            });
        orchestrator.GetAllAsync(current, Arg.Any<CancellationToken>()).Returns(currentSnapshot);
        await using var watcher = new DashboardJobWatcher(orchestrator, changes, NullLogger.Instance);
        watcher.SetOwner(previous);
        var oldUpdates = 0;
        watcher.StartWatching(() =>
        {
            Interlocked.Increment(ref oldUpdates);
            return Task.CompletedTask;
        }, UnexpectedError);
        Assert.Same(previousSnapshot, watcher.WorkItems);
        var oldRefresh = watcher.RefreshAsync();

        watcher.SetOwner(current);
        Assert.True(previousToken.IsCancellationRequested);
        Assert.Empty(watcher.WorkItems);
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
        Assert.Same(currentSnapshot, watcher.WorkItems);
        late.SetResult(previousSnapshot);
        await oldRefresh;
        Assert.Same(currentSnapshot, watcher.WorkItems);

        changes.Publish(previous, ChangeTopic.Jobs);
        changes.Publish(current, ChangeTopic.Inbox("personal"));
        await signal.Task.WaitAsync(Watchdog);
        await watcher.DisposeAsync().AsTask().WaitAsync(Watchdog);
        Assert.Equal(1, oldUpdates);
        await orchestrator.Received(2).GetAllAsync(previous, Arg.Any<CancellationToken>());
        await orchestrator.Received(2).GetAllAsync(current, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DisposalCancelsAnActiveWatchAndPreventsAnotherRefresh()
    {
        var owner = Guid.NewGuid();
        var pending = new TaskCompletionSource<IReadOnlyList<WorkItemProgress>>();
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        CancellationToken token = default;
        orchestrator.GetAllAsync(owner, Arg.Any<CancellationToken>()).Returns(call =>
        {
            token = call.Arg<CancellationToken>();
            return pending.Task.WaitAsync(token);
        });
        var watcher = new DashboardJobWatcher(orchestrator, CreateChanges(), NullLogger.Instance);
        watcher.SetOwner(owner);
        watcher.StartWatching(() => throw new InvalidOperationException("A canceled watch must not publish."), UnexpectedError);

        await watcher.DisposeAsync().AsTask().WaitAsync(Watchdog);
        Assert.True(token.IsCancellationRequested);
        await watcher.RefreshAsync();
        await orchestrator.Received(1).GetAllAsync(owner, Arg.Any<CancellationToken>());
    }

    private static OwnerChanges CreateChanges() => new(new FakeTimeProvider(), NullLogger<OwnerChanges>.Instance);

    private static Task UnexpectedError(Exception error) => Task.FromException(error);

    private static IReadOnlyList<WorkItemProgress> Snapshot(string id) =>
        [new(id, "test", "Synthetic job", WorkItemStatus.Completed, 100, "Done.", DateTimeOffset.UnixEpoch, [], [])];
}
