using NSubstitute;
using TayOs.Accounts;
using TayOs.Models;
using TayOs.Services;
using Xunit;
using static TayOs.Mail.Tests.MailTestHost;

namespace TayOs.Mail.Tests;

[Trait("Category", "Unit")]
public sealed class InboxSyncTests
{
    [Fact]
    public async Task InboxSyncSavesAllPagesAndResumesFromTheLastPageCursor()
    {
        // Arrange
        var inbox = Substitute.For<IInboxChangesFeature>();
        inbox.ReadChangesAsync(null, false, default).Returns(new InboxChanges([Message("old"), Message("keep")], [], "page", true, true));
        inbox.ReadChangesAsync("page", false, default).Returns(new InboxChanges([Message("second-page")], [], "snapshot", false, true));
        inbox.ReadChangesAsync("snapshot", false, default).Returns(new InboxChanges([Message("new")], ["old"], "delta", false, false));
        await using var test = await CreateAsync(inbox);
        await test.RunAsync(MailJobKinds.SyncInbox);

        // Act
        var outcome = await test.RunAsync(MailJobKinds.SyncInbox);

        // Assert
        Assert.Equal(["keep", "new", "second-page"], test.Inbox.Messages(Alias).Select(message => message.Id).Order());
        Assert.Equal("delta", await test.Inbox.GetCursorAsync(Alias, default));
        Assert.Contains("No mailbox changes were made", outcome.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExpiredOrOverfullDeltaIsReplacedWithACompleteSnapshot(bool tooManyPages)
    {
        // Arrange
        var inbox = Substitute.For<IInboxChangesFeature>();
        inbox.ReadChangesAsync(null, false, default).Returns(new InboxChanges([Message("replacement")], [], "reset", false, true));
        inbox.ReadChangesAsync("old", false, default).Returns(_ => tooManyPages
            ? Task.FromResult(new InboxChanges([Message("partial")], [], "old", true, false))
            : Task.FromException<InboxChanges>(new AccountProviderException(AccountProviderFailure.CursorExpired)));
        await using var test = await CreateAsync(inbox);
        await test.Inbox.ApplyAsync(Alias, new([Message("old")], [], true, "old", false), test.Fence, default);

        // Act
        var outcome = await test.RunAsync(MailJobKinds.SyncInbox);

        // Assert
        Assert.Equal("replacement", Assert.Single(test.Inbox.Messages(Alias)).Id);
        Assert.Equal("reset", await test.Inbox.GetCursorAsync(Alias, default));
        Assert.Contains("after a full refresh", Assert.Single(outcome.Result.Summaries).Value);
    }

    [Fact]
    public async Task AFailedPageLeavesTheLastGoodInboxAndCursorAvailableForRetry()
    {
        // Arrange
        var inbox = Substitute.For<IInboxChangesFeature>();
        inbox.ReadChangesAsync("good", false, default).Returns(new InboxChanges([Message("partial")], ["saved"], "page", true, false));
        inbox.ReadChangesAsync("page", false, default)
            .Returns(Task.FromException<InboxChanges>(new AccountProviderException(AccountProviderFailure.Throttled)));
        await using var test = await CreateAsync(inbox);
        await test.Inbox.ApplyAsync(Alias, new([Message("saved")], [], true, "good", false), test.Fence, default);

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunAsync(MailJobKinds.SyncInbox));

        // Assert
        Assert.IsType<TransientJobException>(failure);
        Assert.Equal("saved", Assert.Single(test.Inbox.Messages(Alias)).Id);
        Assert.Equal("good", await test.Inbox.GetCursorAsync(Alias, default));
        Assert.Equal(InboxSyncStatus.Failed, test.Inbox.Failures[Alias].Status);
    }

    [Fact]
    public async Task ARejectedGrantRequiresReconnectAndInvalidatesTheCacheGeneration()
    {
        // Arrange
        var inbox = Substitute.For<IInboxChangesFeature>();
        inbox.ReadChangesAsync(null, false, default)
            .Returns(Task.FromException<InboxChanges>(new AccountProviderException(AccountProviderFailure.ReconnectRequired)));
        await using var test = await CreateAsync(inbox);

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunAsync(MailJobKinds.SyncInbox));

        // Assert
        Assert.IsType<JobReconnectException>(failure);
        Assert.Equal(InboxSyncStatus.Reconnect, test.Inbox.Failures[Alias].Status);
        Assert.Equal(1, await test.CacheGenerationAsync());
    }

    [Fact]
    public async Task AGrantChangedBeforeBindingRetriesWithoutInvalidatingTheNewGeneration()
    {
        // Arrange
        await using var test = await CreateAsync(superseded: true);

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunAsync(MailJobKinds.SyncInbox));

        // Assert
        Assert.IsType<TransientJobException>(failure);
        Assert.Empty(test.Inbox.Failures);
        Assert.Null(test.Inbox.LastBatch);
        Assert.Equal(0, await test.CacheGenerationAsync());
    }

    [Fact]
    public async Task ADeletedGrantRequiresReconnectInsteadOfReadingTheProvider()
    {
        // Arrange
        var inbox = Substitute.For<IInboxChangesFeature>();
        await using var test = await CreateAsync(inbox, missingGrant: true);

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunAsync(MailJobKinds.SyncInbox));

        // Assert
        Assert.IsType<JobReconnectException>(failure);
        Assert.Equal(InboxSyncStatus.Reconnect, test.Inbox.Failures[Alias].Status);
        Assert.Null(test.Inbox.LastBatch);
        await inbox.DidNotReceiveWithAnyArgs().ReadChangesAsync(null, false, default);
    }

    [Fact]
    public async Task ACalendarOnlyAccountCannotSyncTheInbox()
    {
        // Arrange
        var inbox = Substitute.For<IInboxChangesFeature>();
        await using var test = await CreateAsync(inbox, access: ConnectedAccountAccess.CalendarRead);

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunAsync(MailJobKinds.SyncInbox));

        // Assert
        Assert.IsType<JobFailedException>(failure);
        Assert.Null(test.Inbox.LastBatch);
        await inbox.DidNotReceiveWithAnyArgs().ReadChangesAsync(null, false, default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASavedSyncQueuesIndexingOnlyWhenEmbeddingsAreAvailable(bool embeddings)
    {
        // Arrange
        var inbox = Substitute.For<IInboxChangesFeature>();
        inbox.ReadChangesAsync(null, false, default).Returns(new InboxChanges([Message("saved")], [], "saved", false, true));
        await using var test = await CreateAsync(inbox, embeddings: embeddings);

        // Act
        await test.RunAsync(MailJobKinds.SyncInbox);

        // Assert
        Assert.Equal("saved", Assert.Single(test.Inbox.Messages(Alias)).Id);
        if (embeddings)
        {
            var request = Assert.Single(test.Queue.Jobs).Request;
            Assert.Equal((MailJobKinds.EmbedMessages, Alias), (request.Kind, request.ConnectionAlias));
        }
        else
            Assert.Empty(test.Queue.Jobs);
    }

    [Theory]
    [InlineData(InboxWriteResult.ConnectionChanged)]
    [InlineData(InboxWriteResult.CancelRequested)]
    [InlineData(InboxWriteResult.LeaseLost)]
    public async Task AStaleOrCancelledAttemptCannotReplaceTheLastGoodInbox(InboxWriteResult rejection)
    {
        // Arrange
        var inbox = Substitute.For<IInboxChangesFeature>();
        inbox.ReadChangesAsync("good", false, default).Returns(new InboxChanges([Message("new")], ["saved"], "next", false, false));
        await using var test = await CreateAsync(inbox);
        await test.Inbox.ApplyAsync(Alias, new([Message("saved")], [], true, "good", false), test.Fence, default);
        test.Inbox.CheckFence = fence => fence.GrantRevision == test.Revision ? rejection : InboxWriteResult.Saved;

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunAsync(MailJobKinds.SyncInbox));

        // Assert
        if (rejection == InboxWriteResult.ConnectionChanged)
            Assert.IsType<TransientJobException>(failure);
        else
            Assert.IsType<OperationCanceledException>(failure);
        Assert.Equal("saved", Assert.Single(test.Inbox.Messages(Alias)).Id);
        Assert.Equal("good", await test.Inbox.GetCursorAsync(Alias, default));
        if (rejection == InboxWriteResult.CancelRequested)
            Assert.Equal(InboxSyncStatus.Cancelled, test.Inbox.Failures[Alias].Status);
        else
            Assert.Empty(test.Inbox.Failures);
    }
}
