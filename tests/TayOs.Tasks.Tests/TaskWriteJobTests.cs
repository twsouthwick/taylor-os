using TayOs.Services;
using Xunit;
using static TayOs.Tasks.Tests.TasksTestHost;

namespace TayOs.Tasks.Tests;

[Trait("Category", "Unit")]
public sealed class TaskWriteJobTests
{
    [Fact]
    public async Task AQueuedCreateSavesTheNewTaskAndRereadsOnlyItsList()
    {
        // Arrange
        await using var test = await CreateAsync();
        var source = await RefreshedAsync(test, "Personal");
        await RefreshedAsync(test, "Work");
        var list = Item(source, OtherList).Key.List;
        var draft = new TaskDraft("Synthetic title", "Synthetic notes", new TaskDue(new DateDue(new(2026, 8, 2))));
        test.Provider.Reads.Clear();
        var published = test.Changes.Published.Count;

        // Act
        var outcome = await test.RunWriteAsync(new(source.Source, list, TaskWriteAction.Create, draft));

        // Assert
        Assert.Equal("Task created.", outcome.Message);
        Assert.Equal([list], test.Provider.Reads);
        var saved = await test.SourceAsync("Personal");
        var items = Assert.Single(saved.Lists, entry => entry.List.Key == list).Items;
        Assert.Equal(draft, Assert.Single(items, item => item.Fields.Title == draft.Title).Fields);
        Assert.Equal(Item(source), Item(saved));
        Assert.All(test.Changes.Published.Skip(published), change => Assert.Equal(TaskChangeTopics.Sources("Personal"), change.Topic));
    }

    [Fact]
    public async Task AQueuedEditSavesTheEditedFields()
    {
        // Arrange
        await using var test = await CreateAsync();
        var source = await RefreshedAsync(test, "Personal");
        var task = Item(source);
        var edited = task.Fields with { Notes = "Updated notes", Due = null };

        // Act
        var outcome = await test.RunWriteAsync(new(source.Source, task.Key.List, TaskWriteAction.Edit, edited, task.Key.TaskId, task.Version));

        // Assert
        Assert.Equal("Task saved.", outcome.Message);
        Assert.Equal(edited, Item(await test.SourceAsync("Personal")).Fields);
    }

    [Theory]
    [InlineData(false, TaskWriteAction.Complete, "Task completed.")]
    [InlineData(true, TaskWriteAction.Reopen, "Task reopened.")]
    public async Task AQueuedCompletionChangeSavesTheTasksState(bool completedBefore, TaskWriteAction action, string message)
    {
        // Arrange
        await using var test = await CreateAsync();
        test.Provider.Set(Item(await RefreshedAsync(test, "Personal")) with { IsCompleted = completedBefore });
        var source = await RefreshedAsync(test, "Personal");
        var task = Item(source);

        // Act
        var outcome = await test.RunWriteAsync(new(source.Source, task.Key.List, action, TaskId: task.Key.TaskId, Version: task.Version));

        // Assert
        Assert.Equal(message, outcome.Message);
        Assert.Equal(!completedBefore, Item(await test.SourceAsync("Personal")).IsCompleted);
        Assert.Single(test.Provider.Writes);
    }

    [Fact]
    public async Task AQueuedEditOfAnOutdatedVersionFailsAsAConflictWithoutWriting()
    {
        // Arrange
        await using var test = await CreateAsync();
        var source = await RefreshedAsync(test, "Personal");
        var task = Item(source);
        var edit = new TaskWriteRequest(source.Source, task.Key.List, TaskWriteAction.Edit, task.Fields with { Notes = "First" },
            task.Key.TaskId, task.Version);
        await test.RunWriteAsync(edit);

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunWriteAsync(edit));

        // Assert
        Assert.Equal(TaskJobKinds.WriteConflict, Assert.IsType<JobFailedException>(failure).ErrorCode);
        Assert.Single(test.Provider.Writes);
    }

    [Fact]
    public async Task AProviderConflictSavesTheProvidersCurrentVersion()
    {
        // Arrange
        await using var test = await CreateAsync();
        var source = await RefreshedAsync(test, "Personal");
        var task = Item(source);
        test.Provider.ConflictWith = task with { Fields = task.Fields with { Notes = "Changed remotely" }, Version = "remote" };
        var edit = new TaskWriteRequest(source.Source, task.Key.List, TaskWriteAction.Edit,
            task.Fields with { Title = "Synthetic edit" }, task.Key.TaskId, task.Version);

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunWriteAsync(edit));

        // Assert
        Assert.Equal(TaskJobKinds.WriteConflict, Assert.IsType<JobFailedException>(failure).ErrorCode);
        var current = Item(await test.SourceAsync("Personal"));
        Assert.Equal(("remote", "Changed remotely", task.Fields.Title), (current.Version, current.Fields.Notes, current.Fields.Title));
    }

    [Fact]
    public async Task AnUnconfirmedQueuedCreateFailsWithoutExposingTheProviderError()
    {
        // Arrange
        await using var test = await CreateAsync();
        var source = await RefreshedAsync(test, "Personal");
        test.Provider.WriteFailure = new HttpRequestException("private write failure");
        var create = new TaskWriteRequest(source.Source, Item(source).Key.List, TaskWriteAction.Create, new("One write", null, null));

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunWriteAsync(create));

        // Assert
        var error = Assert.IsType<JobFailedException>(failure);
        Assert.Equal(TaskJobKinds.WriteUnconfirmed, error.ErrorCode);
        Assert.DoesNotContain("private write failure", error.ToString());
        Assert.Equal(TaskSourceStatus.OutcomeUnconfirmed, (await test.SourceAsync("Personal")).Status);
        Assert.Equal(1, test.Provider.Creates);
    }

    [Fact]
    public async Task AQueuedChangeForAnotherAccountThanItsJobIsNotSent()
    {
        // Arrange
        await using var test = await CreateAsync();
        var source = await RefreshedAsync(test, "Personal");
        await RefreshedAsync(test, "Work");
        var create = new TaskWriteRequest(source.Source, Item(source).Key.List, TaskWriteAction.Create, new("One write", null, null));

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunWriteAsync(create, alias: "Work"));

        // Assert
        Assert.Equal("task_input_unavailable", Assert.IsType<JobFailedException>(failure).ErrorCode);
        Assert.Equal(0, test.Provider.Creates);
    }

    [Fact]
    public async Task AQueuedChangeThatLostItsLeaseBeforeSendingIsCancelledWithoutWriting()
    {
        // Arrange
        await using var test = await CreateAsync();
        var source = await RefreshedAsync(test, "Personal");
        var job = Guid.NewGuid();
        test.Provider.AfterPrepare = () =>
        {
            test.Store.LoseLease(job);
            return Task.CompletedTask;
        };
        var create = new TaskWriteRequest(source.Source, Item(source).Key.List, TaskWriteAction.Create, new("One write", null, null));

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunWriteAsync(create, jobId: job));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.Equal(0, test.Provider.Creates);
        Assert.Equal(TaskSourceStatus.Fresh, (await test.SourceAsync("Personal")).Status);
    }

    private static async Task<TaskSourceSnapshot> RefreshedAsync(TasksTestHost test, string alias)
    {
        if (test.User.Account(alias) is null)
            test.Connect(alias);
        await test.RefreshAsync(alias);
        return await test.SourceAsync(alias);
    }
}
