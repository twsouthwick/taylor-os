using Microsoft.Extensions.Logging.Abstractions;
using TayOs.Components.Panes.Workstreams;
using TayOs.Models;
using Xunit;

namespace TayOs.Panes.Tests.Workstreams;

[Trait("Category", "Unit")]
public sealed class JobLogStateTests
{
    [Fact]
    public async Task RepeatedParametersDoNotRestartABusyReadButRunningLogsStillRefresh()
    {
        using var state = new JobLogState(NullLogger.Instance);
        var item = TasksTabTests.Job("running", WorkItemStatus.Running);
        var pending = new TaskCompletionSource<IReadOnlyList<JobLogEntry>?>();
        var reads = 0;
        Task<IReadOnlyList<JobLogEntry>?> Read(string id, CancellationToken ct) => ++reads == 1
            ? pending.Task
            : Task.FromResult<IReadOnlyList<JobLogEntry>?>([Entry("Next step")]);

        var load = state.LoadAsync(item, Read);
        Assert.True(state.Loading);
        await state.LoadAsync(item, Read);
        Assert.Equal(1, reads);

        pending.SetResult([Entry("Started")]);
        await load;
        Assert.False(state.Loading);
        Assert.Equal("Started", Assert.Single(state.Entries!).Message);
        await state.LoadAsync(item, Read);
        Assert.Equal("Next step", Assert.Single(state.Entries!).Message);
    }

    [Fact]
    public async Task TerminalFailureCanRecoverAndOnlyACurrentSuccessfulResultIsCached()
    {
        using var state = new JobLogState(NullLogger.Instance);
        var item = TasksTabTests.Job("completed", WorkItemStatus.Completed);
        var reads = 0;
        Task<IReadOnlyList<JobLogEntry>?> Read(string id, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<JobLogEntry>?>(++reads == 1 ? null : []);

        await state.LoadAsync(item, Read);
        Assert.False(state.Loading);
        Assert.Null(state.Entries);
        await state.LoadAsync(item, Read);
        Assert.Empty(state.Entries!);
        await state.LoadAsync(item, Read);
        Assert.Equal(2, reads);

        await state.LoadAsync(item with { UpdatedAt = item.UpdatedAt.AddSeconds(1) }, Read);
        Assert.Equal(3, reads);

        await state.LoadAsync(item with { Id = "another" }, Read);
        await state.LoadAsync(item, Read);
        Assert.Equal(5, reads);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ChangingTheJobOrReaderDiscardsLateResultsAndFailures(bool changeReader, bool fail)
    {
        using var state = new JobLogState(NullLogger.Instance);
        var item = TasksTabTests.Job("sample", WorkItemStatus.Completed);
        var old = new TaskCompletionSource<IReadOnlyList<JobLogEntry>?>();
        var current = new TaskCompletionSource<IReadOnlyList<JobLogEntry>?>();
        CancellationToken oldToken = default;
        Task<IReadOnlyList<JobLogEntry>?> Read(string id, CancellationToken ct)
        {
            if (id != item.Id)
            {
                return current.Task;
            }

            oldToken = ct;
            return old.Task;
        }

        var oldLoad = state.LoadAsync(item, Read);
        var load = changeReader
            ? state.LoadAsync(item, (_, _) => current.Task)
            : state.LoadAsync(item with { Id = "other" }, Read);
        Assert.True(oldToken.IsCancellationRequested);
        Assert.True(state.Loading);

        current.SetResult([Entry("Current scope")]);
        await load;
        if (fail)
        {
            old.SetException(new InvalidOperationException("Obsolete reader failed."));
        }
        else
        {
            old.SetResult([Entry("Previous scope")]);
        }
        await oldLoad;
        Assert.Equal("Current scope", Assert.Single(state.Entries!).Message);
    }

    [Fact]
    public async Task UnexpectedFailureFromTheCurrentReaderStillSurfaces()
    {
        using var state = new JobLogState(NullLogger.Instance);
        var item = TasksTabTests.Job("running", WorkItemStatus.Running);
        var error = new InvalidOperationException("Current reader failed.");
        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() =>
            state.LoadAsync(item, (_, _) => Task.FromException<IReadOnlyList<JobLogEntry>?>(error))));
    }

    [Fact]
    public async Task DisposingCancelsTheReadAndPreventsNewReads()
    {
        var state = new JobLogState(NullLogger.Instance);
        var item = TasksTabTests.Job("running", WorkItemStatus.Running);
        var pending = new TaskCompletionSource<IReadOnlyList<JobLogEntry>?>();
        CancellationToken token = default;
        var load = state.LoadAsync(item, (_, ct) =>
        {
            token = ct;
            return pending.Task.WaitAsync(ct);
        });

        state.Dispose();
        Assert.True(token.IsCancellationRequested);
        await load;
        Assert.Null(state.Entries);
        await state.LoadAsync(item, (_, _) => throw new InvalidOperationException("Read after disposal"));
    }

    private static JobLogEntry Entry(string message) => new(DateTimeOffset.UnixEpoch, 1, "Information", message);
}
