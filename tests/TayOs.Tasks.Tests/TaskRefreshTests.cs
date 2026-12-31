using TayOs.Accounts;
using TayOs.Services;
using Xunit;
using static TayOs.Tasks.Tests.TasksTestHost;

namespace TayOs.Tasks.Tests;

[Trait("Category", "Unit")]
public sealed class TaskRefreshTests
{
    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public async Task SavedTaskListsDistinguishProviderWriteSupportFromTheOwnersGrant(
        bool supportsWrites, bool grantedWrites, bool credential)
    {
        // Arrange
        await using var test = await CreateAsync(supportsWrites, credential);
        var alias = test.Connect("Tasks", write: grantedWrites);
        await test.RefreshAsync(alias);

        // Act
        var source = await test.SourceAsync(alias);

        // Assert
        Assert.NotEmpty(source.Lists);
        Assert.Equal(!supportsWrites, source.IsReadOnlySource);
        Assert.Equal(supportsWrites, source.CanChangeAccess);
        Assert.Equal(grantedWrites, source.HasWriteGrant);
    }

    [Fact]
    public async Task ARefreshSavesEveryListUnderItsOwnAccountAndListIdentity()
    {
        // Arrange
        await using var test = await CreateAsync();
        var personal = test.Connect("Personal", write: false);
        var work = test.Connect("Work");

        // Act
        await test.RefreshAsync(personal);

        // Assert
        var source = await test.SourceAsync(personal);
        Assert.Equal((TaskSourceStatus.Fresh, Now, false), (source.Status, source.LastGoodAt, source.HasWriteGrant));
        Assert.Equal([Primary, OtherList], source.Lists.Select(list => list.List.Key.ListId));
        Assert.Equal("Personal: Primary", Item(source).Fields.Title);
        Assert.Equal("Personal: primary", Item(source, OtherList).Fields.Title);
        Assert.Equal(TaskId, Item(source, OtherList).Key.TaskId);
        Assert.Equal(new DateOnly(2026, 8, 1), Item(source).Fields.Due!.Value.InTimeZone(TimeZoneInfo.Utc));
        Assert.Equal(new DateOnly(2026, 8, 1), Item(source, OtherList).Fields.Due!.Value.InTimeZone(TimeZoneInfo.Utc));
        var unrefreshed = await test.SourceAsync(work);
        Assert.Equal((TaskSourceStatus.NotRefreshed, true), (unrefreshed.Status, unrefreshed.HasWriteGrant));
        Assert.Empty(unrefreshed.Lists);
        Assert.Equal([(test.Owner, TaskChangeTopics.Sources(personal))], test.Changes.Published);
    }

    [Fact]
    public async Task AFailedRefreshKeepsTheLastGoodListsAsStaleWithoutExposingTheProviderError()
    {
        // Arrange
        await using var test = await CreateAsync();
        var personal = test.Connect("Personal");
        await test.RefreshAsync(personal);
        var first = await test.SourceAsync(personal);
        test.Clock.Advance(TimeSpan.FromMinutes(1));
        test.Provider.AfterList = (_, list) => list == OtherList ? throw new HttpRequestException("private response") : Task.CompletedTask;

        // Act
        var failure = await Record.ExceptionAsync(() => test.RefreshAsync(personal));

        // Assert
        var error = Assert.IsType<JobFailedException>(failure);
        Assert.Equal("tasks_unavailable", error.ErrorCode);
        Assert.DoesNotContain("private response", error.ToString());
        var stale = await test.SourceAsync(personal);
        Assert.Equal((TaskSourceStatus.Stale, first.LastGoodAt), (stale.Status, stale.LastGoodAt));
        Assert.Equal(first.Lists.SelectMany(list => list.Items), stale.Lists.SelectMany(list => list.Items));
    }

    [Fact]
    public async Task AMissingSourceDetailNamesTheStoredListInTheRefreshMessage()
    {
        // Arrange
        await using var test = await CreateAsync();
        var personal = test.Connect("Personal");
        test.Provider.ListName = "Groceries";
        await test.RefreshAsync(personal);
        var detail = AccountProviderFailureDetail.MissingSource(OtherList);
        test.Provider.AfterList = (_, _) => throw new AccountProviderException(AccountProviderFailure.Transient) { Detail = detail };

        // Act
        var failure = await Record.ExceptionAsync(() => test.RefreshAsync(personal));

        // Assert
        var error = Assert.IsType<JobFailedException>(failure);
        Assert.Equal($"{GenericFailure} {detail.Describe("Groceries")}", error.Message);
        Assert.Equal(TaskSourceStatus.Stale, (await test.SourceAsync(personal)).Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-stored-list")]
    public async Task ARefreshFailureWithoutAStoredSourceDetailKeepsTheGenericMessage(string? sourceId)
    {
        // Arrange
        await using var test = await CreateAsync();
        var personal = test.Connect("Personal");
        await test.RefreshAsync(personal);
        var detail = sourceId is null ? null : AccountProviderFailureDetail.MissingSource(sourceId);
        test.Provider.AfterList = (_, _) => throw new AccountProviderException(AccountProviderFailure.Transient) { Detail = detail };

        // Act
        var failure = await Record.ExceptionAsync(() => test.RefreshAsync(personal));

        // Assert
        Assert.Equal(GenericFailure, Assert.IsType<JobFailedException>(failure).Message);
    }

    [Fact]
    public async Task AFailedFirstRefreshMarksTheSourceUnavailable()
    {
        // Arrange
        await using var test = await CreateAsync();
        var personal = test.Connect("Personal");
        test.Provider.AfterList = (_, _) => throw new HttpRequestException("private response");

        // Act
        var failure = await Record.ExceptionAsync(() => test.RefreshAsync(personal));

        // Assert
        Assert.IsType<JobFailedException>(failure);
        var source = await test.SourceAsync(personal);
        Assert.Equal((TaskSourceStatus.Unavailable, null), (source.Status, source.LastGoodAt));
        Assert.Empty(source.Lists);
    }

    [Fact]
    public async Task ARejectedGrantHidesTheListsEvenWhenTheRefreshWasCancelledAndLostItsLease()
    {
        // Arrange
        await using var test = await CreateAsync();
        var personal = test.Connect("Personal");
        await test.RefreshAsync(personal);
        var job = Guid.NewGuid();
        using var cancellation = new CancellationTokenSource();
        test.Provider.AfterList = (_, _) =>
        {
            test.Store.LoseLease(job);
            cancellation.Cancel();
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        };

        // Act
        var failure = await Record.ExceptionAsync(() => test.RefreshAsync(personal, job, cancellation.Token));

        // Assert
        Assert.IsType<JobReconnectException>(failure);
        var rejected = await test.SourceAsync(personal);
        Assert.Equal(TaskSourceStatus.Reconnect, rejected.Status);
        Assert.Empty(rejected.Lists);
    }

    [Fact]
    public async Task AnUnavailableProviderShowsTheSourceAsUnavailableWithoutItsLists()
    {
        // Arrange
        await using var test = await CreateAsync();
        var personal = test.Connect("Personal");
        await test.RefreshAsync(personal);
        await test.RemoveProviderAsync(personal);

        // Act
        var sources = await test.User.Tasks.Snapshots.ReadAsync(default);

        // Assert
        var unbound = Assert.Single(sources);
        Assert.Equal((TaskSourceStatus.Unavailable, false), (unbound.Status, unbound.HasWriteGrant));
        Assert.Empty(unbound.Lists);
    }

    [Fact]
    public async Task AReconnectDuringARefreshDiscardsTheReadAndThePreviousGrantsLists()
    {
        // Arrange
        await using var test = await CreateAsync();
        var work = test.Connect("Work");
        await test.RefreshAsync(work);
        test.Provider.AfterList = (_, list) =>
        {
            if (list == OtherList)
                test.Reconnect(work, write: false);
            return Task.CompletedTask;
        };

        // Act
        var failure = await Record.ExceptionAsync(() => test.RefreshAsync(work));

        // Assert
        Assert.Equal("tasks_source_changed", Assert.IsType<JobFailedException>(failure).ErrorCode);
        var reconnected = await test.SourceAsync(work);
        Assert.Equal((TaskSourceStatus.NotRefreshed, false), (reconnected.Status, reconnected.HasWriteGrant));
        Assert.Empty(reconnected.Lists);
    }

    [Fact]
    public async Task ARefreshThatLostItsLeaseSavesNothing()
    {
        // Arrange
        await using var test = await CreateAsync();
        var personal = test.Connect("Personal");
        var job = Guid.NewGuid();
        test.Provider.AfterList = (_, _) =>
        {
            test.Store.LoseLease(job);
            return Task.CompletedTask;
        };

        // Act
        var failure = await Record.ExceptionAsync(() => test.RefreshAsync(personal, job));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.Equal(TaskSourceStatus.NotRefreshed, (await test.SourceAsync(personal)).Status);
        Assert.Empty(test.Changes.Published);
    }

    [Fact]
    public async Task OnlyACompleteRefreshClearsAnUnconfirmedWrite()
    {
        // Arrange
        await using var test = await CreateAsync();
        var personal = test.Connect("Personal");
        await test.RefreshAsync(personal);
        var source = await test.SourceAsync(personal);
        test.Provider.WriteFailure = new HttpRequestException("private write failure");
        await test.Mutations.CreateAsync(source.Source, Item(source).Key.List, new("One write", null, null), default);
        test.Provider.AfterList = (_, _) => throw new HttpRequestException("private response");
        await Record.ExceptionAsync(() => test.RefreshAsync(personal));
        var afterFailedRead = (await test.SourceAsync(personal)).Status;
        test.Provider.AfterList = null;

        // Act
        await test.RefreshAsync(personal);

        // Assert
        Assert.Equal(TaskSourceStatus.OutcomeUnconfirmed, afterFailedRead);
        Assert.Equal(TaskSourceStatus.Fresh, (await test.SourceAsync(personal)).Status);
    }

    private const string GenericFailure = "Tasks could not be refreshed. The last good snapshot was kept.";
}
