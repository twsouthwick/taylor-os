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
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(
            Task.FromResult(before),
            delayed.Task,
            Task.FromException<IReadOnlyList<WorkItemProgress>>(new NpgsqlException("Synthetic failure", new TimeoutException())),
            Task.FromResult(recovered),
            Task.FromException<IReadOnlyList<WorkItemProgress>>(unexpected));
        await using var watcher = new DashboardJobWatcher(NullLogger.Instance, TransientFailures);
        watcher.SetOwner(UserWithJobs(owner, orchestrator, CreateChanges()));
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
    public async Task ReplacingTheOwnerCancelsTheOldWatchAndRejectsAnOutstandingRefresh()
    {
        // Arrange
        var previous = Guid.NewGuid();
        var current = Guid.NewGuid();
        var late = new TaskCompletionSource<IReadOnlyList<WorkItemProgress>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var changes = CreateChanges();
        var previousJobs = Substitute.For<IAgentOrchestratorService>();
        var currentJobs = Substitute.For<IAgentOrchestratorService>();
        var previousSnapshot = Snapshot("previous");
        var currentSnapshot = Snapshot("current");
        var updatedSnapshot = Snapshot("updated");
        CancellationToken previousToken = default;
        previousJobs.GetAllAsync(Arg.Any<CancellationToken>()).Returns(
            _ => Task.FromResult(previousSnapshot),
            call =>
            {
                previousToken = call.Arg<CancellationToken>();
                return late.Task;
            });
        currentJobs.GetAllAsync(Arg.Any<CancellationToken>()).Returns(
            _ => Task.FromResult(currentSnapshot),
            _ => Task.FromResult(updatedSnapshot));
        await using var watcher = new DashboardJobWatcher(NullLogger.Instance, TransientFailures);
        watcher.SetOwner(UserWithJobs(previous, previousJobs, changes));
        var oldUpdates = 0;
        watcher.StartWatching(() =>
        {
            Interlocked.Increment(ref oldUpdates);
            return Task.CompletedTask;
        }, UnexpectedError);
        var beforeSwitch = watcher.WorkItems;
        var oldRefresh = watcher.RefreshAsync();
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updates = 0;

        // Act
        watcher.SetOwner(UserWithJobs(current, currentJobs, changes));
        var afterSwitch = watcher.WorkItems;
        watcher.StartWatching(() =>
        {
            if (Interlocked.Increment(ref updates) == 2)
            {
                signal.SetResult();
            }
            return Task.CompletedTask;
        }, UnexpectedError);
        var firstCurrentSnapshot = watcher.WorkItems;
        late.SetResult(previousSnapshot);
        await oldRefresh;
        var afterObsoleteRead = watcher.WorkItems;

        changes.Publish(previous, ChangeTopic.Jobs);
        changes.Publish(current, ChangeTopic.Jobs);
        await signal.Task.WaitAsync(Watchdog);
        var afterCurrentChange = watcher.WorkItems;
        await watcher.DisposeAsync().AsTask().WaitAsync(Watchdog);

        // Assert
        Assert.Same(previousSnapshot, beforeSwitch);
        Assert.True(previousToken.IsCancellationRequested);
        Assert.Empty(afterSwitch);
        Assert.Same(currentSnapshot, firstCurrentSnapshot);
        Assert.Same(currentSnapshot, afterObsoleteRead);
        Assert.Same(updatedSnapshot, afterCurrentChange);
        Assert.Equal(1, oldUpdates);
    }

    [Fact]
    public async Task DisposingTheWatcherCancelsThePendingReadAndSkipsLaterReads()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var pending = new TaskCompletionSource<IReadOnlyList<WorkItemProgress>>();
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        CancellationToken token = default;
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(call =>
        {
            token = call.Arg<CancellationToken>();
            return pending.Task.WaitAsync(token);
        });
        var watcher = new DashboardJobWatcher(NullLogger.Instance, TransientFailures);
        watcher.SetOwner(UserWithJobs(owner, orchestrator, CreateChanges()));
        watcher.StartWatching(() => throw new InvalidOperationException("A canceled watch must not publish."), UnexpectedError);

        // Act
        await watcher.DisposeAsync().AsTask().WaitAsync(Watchdog);
        await watcher.RefreshAsync();

        // Assert
        Assert.True(token.IsCancellationRequested);
        Assert.Empty(watcher.WorkItems);
        await orchestrator.Received(1).GetAllAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OnlyJobChangesWakeTheWatchAndOnlyChangedJobsRender()
    {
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

        // Panes watch their own topics; the dashboard doesn't re-read jobs for them.
        changes.Publish(owner, MailChangeTopics.Inbox());
        changes.Publish(owner, ChangeTopic.Account("personal"));
        changes.Publish(Guid.NewGuid(), ChangeTopic.Jobs);
        Assert.Equal(1, reads);

        // An unchanged snapshot is read but not rendered; a changed one is.
        changes.Publish(owner, ChangeTopic.Jobs);
        await secondRead.Task.WaitAsync(Watchdog);
        changes.Publish(owner, ChangeTopic.Jobs);
        var rendered = await renders.Reader.ReadAsync().AsTask().WaitAsync(Watchdog);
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
