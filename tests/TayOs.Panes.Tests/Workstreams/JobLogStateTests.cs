using Microsoft.Extensions.Logging.Abstractions;
using TayOs.Components.Panes.Workstreams;
using TayOs.Models;
using Xunit;

namespace TayOs.Panes.Tests.Workstreams;

[Trait("Category", "Unit")]
public sealed class JobLogStateTests
{
    [Fact]
    public async Task RepeatedParametersDoNotRestartABusyRead()
    {
        // Arrange
        using var state = new JobLogState(NullLogger.Instance);
        var item = TasksTabTests.Job("running", WorkItemStatus.Running);
        var pending = new TaskCompletionSource<IReadOnlyList<JobLogEntry>?>();
        var reads = 0;
        Task<IReadOnlyList<JobLogEntry>?> Read(string id, CancellationToken ct) => ++reads == 1
            ? pending.Task
            : Task.FromResult<IReadOnlyList<JobLogEntry>?>([]);
        var load = state.LoadAsync(item, Read);

        // Act
        await state.LoadAsync(item, Read);
        var loading = state.Loading;
        pending.SetResult([]);
        await load;

        // Assert
        Assert.True(loading);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task CompletingAPendingReadPublishesTheEntriesAndStopsLoading()
    {
        // Arrange
        using var state = new JobLogState(NullLogger.Instance);
        var item = TasksTabTests.Job("running", WorkItemStatus.Running);
        var pending = new TaskCompletionSource<IReadOnlyList<JobLogEntry>?>();
        var load = state.LoadAsync(item, (_, _) => pending.Task);

        // Act
        pending.SetResult([Entry("Started")]);
        await load;

        // Assert
        Assert.False(state.Loading);
        Assert.Equal("Started", Assert.Single(state.Entries!).Message);
    }

    [Fact]
    public async Task AnUnchangedRunningJobStillRefreshesItsLog()
    {
        // Arrange
        using var state = new JobLogState(NullLogger.Instance);
        var item = TasksTabTests.Job("running", WorkItemStatus.Running);
        var entries = new[] { Entry("Started") };
        Task<IReadOnlyList<JobLogEntry>?> Read(string id, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<JobLogEntry>?>(entries);
        await state.LoadAsync(item, Read);
        entries = [Entry("Next step")];

        // Act
        await state.LoadAsync(item, Read);

        // Assert
        Assert.Equal("Next step", Assert.Single(state.Entries!).Message);
    }

    [Fact]
    public async Task AnUnavailableTerminalLogStopsLoadingWithoutEntries()
    {
        // Arrange
        using var state = new JobLogState(NullLogger.Instance);
        var item = TasksTabTests.Job("completed", WorkItemStatus.Completed);

        // Act
        await state.LoadAsync(item, (_, _) => Task.FromResult<IReadOnlyList<JobLogEntry>?>(null));

        // Assert
        Assert.False(state.Loading);
        Assert.Null(state.Entries);
    }

    [Fact]
    public async Task RereadingAnUnavailableTerminalLogCanRecover()
    {
        // Arrange
        using var state = new JobLogState(NullLogger.Instance);
        var item = TasksTabTests.Job("completed", WorkItemStatus.Completed);
        var reads = 0;
        Task<IReadOnlyList<JobLogEntry>?> Read(string id, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<JobLogEntry>?>(++reads == 1 ? null : []);
        await state.LoadAsync(item, Read);

        // Act
        await state.LoadAsync(item, Read);

        // Assert
        Assert.Empty(state.Entries!);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    public async Task ACompletedJobsSuccessfulLogIsCachedOnlyForTheSameVersion(int secondsLater, int expectedReads)
    {
        // Arrange
        using var state = new JobLogState(NullLogger.Instance);
        var item = TasksTabTests.Job("completed", WorkItemStatus.Completed);
        var reads = 0;
        Task<IReadOnlyList<JobLogEntry>?> Read(string id, CancellationToken ct)
        {
            reads++;
            return Task.FromResult<IReadOnlyList<JobLogEntry>?>([]);
        }
        await state.LoadAsync(item, Read);
        var updated = item with { UpdatedAt = item.UpdatedAt.AddSeconds(secondsLater) };

        // Act
        await state.LoadAsync(updated, Read);

        // Assert
        Assert.Equal(expectedReads, reads);
    }

    [Fact]
    public async Task ReturningToACompletedJobRereadsItsLog()
    {
        // Arrange
        using var state = new JobLogState(NullLogger.Instance);
        var item = TasksTabTests.Job("completed", WorkItemStatus.Completed);
        var reads = new List<string>();
        Task<IReadOnlyList<JobLogEntry>?> Read(string id, CancellationToken ct)
        {
            reads.Add(id);
            return Task.FromResult<IReadOnlyList<JobLogEntry>?>([]);
        }
        await state.LoadAsync(item, Read);
        await state.LoadAsync(item with { Id = "another" }, Read);

        // Act
        await state.LoadAsync(item, Read);

        // Assert
        Assert.Equal([item.Id, "another", item.Id], reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangingTheJobOrReaderCancelsThePendingReadAndShowsLoading(bool changeReader)
    {
        // Arrange
        using var state = new JobLogState(NullLogger.Instance);
        var reads = new ScopedReads();
        var oldLoad = reads.LoadOriginalAsync(state);

        // Act
        var load = reads.LoadCurrentAsync(state, changeReader);
        var loading = state.Loading;
        reads.Current.SetResult([]);
        reads.Original.SetResult([]);
        await Task.WhenAll(load, oldLoad);

        // Assert
        Assert.True(reads.OriginalToken.IsCancellationRequested);
        Assert.True(loading);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ChangingTheJobOrReaderDiscardsLateResultsAndFailures(bool changeReader, bool fail)
    {
        // Arrange
        using var state = new JobLogState(NullLogger.Instance);
        var reads = new ScopedReads();
        var oldLoad = reads.LoadOriginalAsync(state);
        var load = reads.LoadCurrentAsync(state, changeReader);
        reads.Current.SetResult([Entry("Current scope")]);
        await load;

        // Act
        if (fail)
        {
            reads.Original.SetException(new InvalidOperationException("Obsolete reader failed."));
        }
        else
        {
            reads.Original.SetResult([Entry("Previous scope")]);
        }
        await oldLoad;

        // Assert
        Assert.Equal("Current scope", Assert.Single(state.Entries!).Message);
    }

    [Fact]
    public async Task UnexpectedFailureFromTheCurrentReaderStillSurfaces()
    {
        // Arrange
        using var state = new JobLogState(NullLogger.Instance);
        var item = TasksTabTests.Job("running", WorkItemStatus.Running);
        var error = new InvalidOperationException("Current reader failed.");

        // Act
        var failure = await Record.ExceptionAsync(() =>
            state.LoadAsync(item, (_, _) => Task.FromException<IReadOnlyList<JobLogEntry>?>(error)));

        // Assert
        Assert.Same(error, failure);
    }

    [Fact]
    public async Task DisposingCancelsThePendingReadWithoutPublishingEntries()
    {
        // Arrange
        var state = new JobLogState(NullLogger.Instance);
        var item = TasksTabTests.Job("running", WorkItemStatus.Running);
        var pending = new TaskCompletionSource<IReadOnlyList<JobLogEntry>?>();
        CancellationToken token = default;
        var load = state.LoadAsync(item, (_, ct) =>
        {
            token = ct;
            return pending.Task.WaitAsync(ct);
        });

        // Act
        state.Dispose();

        // Assert
        Assert.True(token.IsCancellationRequested);
        await load;
        Assert.Null(state.Entries);
    }

    [Fact]
    public async Task ADisposedStateIgnoresRequestsToRead()
    {
        // Arrange
        var state = new JobLogState(NullLogger.Instance);
        var item = TasksTabTests.Job("running", WorkItemStatus.Running);
        state.Dispose();
        var reads = 0;
        Task<IReadOnlyList<JobLogEntry>?> Read(string id, CancellationToken ct)
        {
            reads++;
            return Task.FromResult<IReadOnlyList<JobLogEntry>?>([]);
        }

        // Act
        await state.LoadAsync(item, Read);

        // Assert
        Assert.Equal(0, reads);
    }

    private sealed class ScopedReads
    {
        private readonly WorkItemProgress _item = TasksTabTests.Job("sample", WorkItemStatus.Completed);

        public TaskCompletionSource<IReadOnlyList<JobLogEntry>?> Original { get; } = new();
        public TaskCompletionSource<IReadOnlyList<JobLogEntry>?> Current { get; } = new();
        public CancellationToken OriginalToken { get; private set; }

        public Task LoadOriginalAsync(JobLogState state) => state.LoadAsync(_item, Read);

        public Task LoadCurrentAsync(JobLogState state, bool changeReader) => changeReader
            ? state.LoadAsync(_item, (_, _) => Current.Task)
            : state.LoadAsync(_item with { Id = "other" }, Read);

        private Task<IReadOnlyList<JobLogEntry>?> Read(string id, CancellationToken ct)
        {
            if (id != _item.Id)
            {
                return Current.Task;
            }

            OriginalToken = ct;
            return Original.Task;
        }
    }

    private static JobLogEntry Entry(string message) => new(DateTimeOffset.UnixEpoch, 1, "Information", message);
}
