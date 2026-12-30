using TayOs.Accounts;
using TayOs.Services;
using Xunit;
using static TayOs.Tasks.Tests.TasksTestHost;

namespace TayOs.Tasks.Tests;

[Trait("Category", "Unit")]
public sealed class TaskMutationTests
{
    private static readonly TaskDraft Draft = new("Synthetic edit", null, new TaskDue(new DateDue(new DateOnly(2026, 8, 2))));

    [Fact]
    public async Task AChangeForAnotherOwnersSourceIsRejected()
    {
        // Arrange
        await using var test = await CreateAsync();
        var source = await RefreshedAsync(test, "Personal");
        await using var other = await test.OpenOtherOwnerAsync();

        // Act
        var failure = await Record.ExceptionAsync(() =>
            other.Tasks.Mutations.CreateAsync(source.Source, Item(source).Key.List, Draft, default));

        // Assert
        Assert.IsType<UnauthorizedAccessException>(failure);
        Assert.Equal(0, test.Provider.Creates);
    }

    [Fact]
    public async Task AChangeToAListOnAnotherAccountIsRejected()
    {
        // Arrange
        await using var test = await CreateAsync();
        var source = await RefreshedAsync(test, "Personal");
        var work = await RefreshedAsync(test, "Work");

        // Act
        var failure = await Record.ExceptionAsync(() =>
            test.Mutations.CreateAsync(source.Source, Item(work).Key.List, Draft, default));

        // Assert
        Assert.IsType<UnauthorizedAccessException>(failure);
        Assert.Equal(0, test.Provider.Creates);
    }

    [Fact]
    public async Task AnEditInAListThatIsNoLongerSavedReportsTheSnapshotChanged()
    {
        // Arrange
        await using var test = await CreateAsync();
        var source = await RefreshedAsync(test, "Personal");
        var task = Item(source);

        // Act
        var result = await test.Mutations.EditAsync(source.Source, new(new("Personal", "missing list"), TaskId), task.Version, Draft, default);

        // Assert
        Assert.True(result is TaskSnapshotChanged);
        Assert.Empty(test.Provider.Writes);
    }

    [Fact]
    public async Task AnEditOfAnOldVersionReturnsTheSavedTaskAsAConflict()
    {
        // Arrange
        await using var test = await CreateAsync();
        var source = await RefreshedAsync(test, "Personal");
        var task = Item(source);

        // Act
        var result = await test.Mutations.EditAsync(source.Source, task.Key, "old-etag", Draft, default);

        // Assert
        Assert.True(result is TaskConflict conflict && conflict.Current == task);
        Assert.Empty(test.Provider.Writes);
    }

    [Fact]
    public async Task ACreateWithAnEmptyDueDateIsRejected()
    {
        // Arrange
        await using var test = await CreateAsync();
        var source = await RefreshedAsync(test, "Personal");

        // Act
        var failure = await Record.ExceptionAsync(() =>
            test.Mutations.CreateAsync(source.Source, Item(source).Key.List, Draft with { Due = default(TaskDue) }, default));

        // Assert
        Assert.IsType<ArgumentException>(failure);
        Assert.Equal(0, test.Provider.Creates);
    }

    [Fact]
    public async Task AnEditCantChangeATimedDueDate()
    {
        // Arrange
        await using var test = await CreateAsync();
        var source = await RefreshedAsync(test, "Personal");
        var timed = Item(source, OtherList);

        // Act
        var failure = await Record.ExceptionAsync(() => test.Mutations.EditAsync(source.Source, timed.Key, timed.Version,
            Draft with { Due = new TaskDue(new TimedDue(DateTimeOffset.UnixEpoch)) }, default));

        // Assert
        Assert.IsType<ArgumentException>(failure);
        Assert.Empty(test.Provider.Writes);
    }

    [Fact]
    public async Task AnEditSendsOneWriteAndRereadsOnlyItsList()
    {
        // Arrange
        await using var test = await CreateAsync();
        var source = await RefreshedAsync(test, "Personal");
        await RefreshedAsync(test, "Work");
        var timed = Item(source, OtherList);
        test.Provider.Reads.Clear();
        var published = test.Changes.Published.Count;

        // Act
        var result = await test.Mutations.EditAsync(source.Source, timed.Key, timed.Version, timed.Fields with { Notes = "Updated" }, default);

        // Assert
        Assert.True(result is TaskItem { Fields.Notes: "Updated" });
        Assert.Equal(timed, Assert.Single(test.Provider.Writes));
        Assert.Equal([timed.Key.List], test.Provider.Reads);
        var saved = await test.SourceAsync("Personal");
        Assert.Equal((TaskSourceStatus.Fresh, "Updated"), (saved.Status, Item(saved, OtherList).Fields.Notes));
        Assert.Equal(TaskSourceStatus.Fresh, (await test.SourceAsync("Work")).Status);
        Assert.All(test.Changes.Published.Skip(published), change => Assert.Equal(TaskChangeTopics.Sources("Personal"), change.Topic));
    }

    [Fact]
    public async Task CompletingACompletedTaskReturnsItWithoutWriting()
    {
        // Arrange
        await using var test = await CreateAsync();
        var source = await RefreshedAsync(test, "Personal");
        var task = Item(source);
        test.Provider.Set(task with { IsCompleted = true });
        await test.RefreshAsync("Personal");

        // Act
        var result = await test.Mutations.SetCompletedAsync(source.Source, task.Key, task.Version, true, default);

        // Assert
        Assert.True(result is TaskItem { IsCompleted: true });
        Assert.Empty(test.Provider.Writes);
    }

    [Fact]
    public async Task AnUnconfirmedCreateMarksTheSourceSoTheSameChangeIsNeverSentAgain()
    {
        // Arrange
        await using var test = await CreateAsync();
        var source = await RefreshedAsync(test, "Personal");
        var list = Item(source).Key.List;
        TaskSourceStatus? statusDuringCreate = null;
        test.Provider.AfterCreate = async () => statusDuringCreate = (await test.SourceAsync("Personal")).Status;
        test.Provider.WriteFailure = new HttpRequestException("private write failure");
        var first = await test.Mutations.CreateAsync(source.Source, list, Draft, default);

        // Act
        var second = await test.Mutations.CreateAsync(source.Source, list, Draft, default);

        // Assert
        Assert.True(first is TaskOutcomeUnconfirmed);
        Assert.Equal(TaskSourceStatus.OutcomeUnconfirmed, statusDuringCreate);
        Assert.True(second is TaskSnapshotChanged);
        Assert.Equal(1, test.Provider.Creates);
        Assert.Equal(TaskSourceStatus.OutcomeUnconfirmed, (await test.SourceAsync("Personal")).Status);
    }

    [Fact]
    public async Task AReceiptThatCantBeSavedLeavesTheOutcomeUnconfirmed()
    {
        // Arrange
        await using var test = await CreateAsync();
        var source = await RefreshedAsync(test, "Personal");
        test.Store.FailNextReceipt = true;

        // Act
        var result = await test.Mutations.CreateAsync(source.Source, Item(source).Key.List, Draft, default);

        // Assert
        Assert.True(result is TaskOutcomeUnconfirmed);
        Assert.Equal(1, test.Provider.Creates);
        Assert.Equal(TaskSourceStatus.OutcomeUnconfirmed, (await test.SourceAsync("Personal")).Status);
        Assert.Equal(0, test.Store.OpenHolds);
    }

    [Fact]
    public async Task AProviderAnswerForAnotherTaskIsTreatedAsUnconfirmed()
    {
        // Arrange
        await using var test = await CreateAsync();
        var source = await RefreshedAsync(test, "Personal");
        var task = Item(source);
        test.Provider.AnswerWith = Item(source, OtherList);

        // Act
        var result = await test.Mutations.SetCompletedAsync(source.Source, task.Key, task.Version, true, default);

        // Assert
        Assert.True(result is TaskOutcomeUnconfirmed);
        Assert.Equal(TaskSourceStatus.OutcomeUnconfirmed, (await test.SourceAsync("Personal")).Status);
    }

    [Fact]
    public async Task ARejectedGrantWhilePreparingHidesTheListsEvenWhenTheChangeWasCancelled()
    {
        // Arrange
        await using var test = await CreateAsync();
        var source = await RefreshedAsync(test, "Personal");
        var task = Item(source);
        using var cancellation = new CancellationTokenSource();
        test.Provider.AfterPrepare = () =>
        {
            cancellation.Cancel();
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        };

        // Act
        var result = await test.Mutations.SetCompletedAsync(source.Source, task.Key, task.Version, true, cancellation.Token);

        // Assert
        Assert.True(result is TaskAccessLost { Reconnect: true });
        var rejected = await test.SourceAsync("Personal");
        Assert.Equal(TaskSourceStatus.Reconnect, rejected.Status);
        Assert.Empty(rejected.Lists);
        Assert.Empty(test.Provider.Writes);
    }

    [Fact]
    public async Task AReconnectWhilePreparingStopsTheChangeBeforeItIsSent()
    {
        // Arrange
        await using var test = await CreateAsync();
        var source = await RefreshedAsync(test, "Personal");
        var task = Item(source);
        test.Provider.AfterPrepare = () =>
        {
            test.Reconnect("Personal", write: false);
            return Task.CompletedTask;
        };

        // Act
        var result = await test.Mutations.SetCompletedAsync(source.Source, task.Key, task.Version, true, default);

        // Assert
        Assert.True(result is TaskAccessLost { Reconnect: false });
        Assert.Empty(test.Provider.Writes);
        Assert.Empty((await test.SourceAsync("Personal")).Lists);
    }

    [Fact]
    public async Task AChangeCancelledAfterItsCheckpointIsNotSentAndKeepsTheSourceFresh()
    {
        // Arrange
        await using var test = await CreateAsync();
        var source = await RefreshedAsync(test, "Personal");
        var task = Item(source);
        using var cancellation = new CancellationTokenSource();
        // The checkpoint publishes the source change once it is saved, before the provider is contacted.
        using var checkpointed = test.User.Changes.Watch(TaskChangeTopics.Sources("Personal"))
            .RegisterChangeCallback(_ => cancellation.Cancel(), null);

        // Act
        var result = await test.Mutations.SetCompletedAsync(source.Source, task.Key, task.Version, true, cancellation.Token);

        // Assert
        Assert.True(cancellation.IsCancellationRequested);
        Assert.True(result is TaskWriteUnavailable);
        Assert.Empty(test.Provider.Writes);
        Assert.Equal(TaskSourceStatus.Fresh, (await test.SourceAsync("Personal")).Status);
    }

    private static async Task<TaskSourceSnapshot> RefreshedAsync(TasksTestHost test, string alias)
    {
        test.Connect(alias);
        await test.RefreshAsync(alias);
        return await test.SourceAsync(alias);
    }
}
