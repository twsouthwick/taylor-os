using NSubstitute;
using TayOs.Accounts;
using TayOs.Models;
using TayOs.Services;
using Xunit;
using static TayOs.Mail.Tests.MailTestHost;

namespace TayOs.Mail.Tests;

[Trait("Category", "Unit")]
public sealed class MailFolderSyncTests
{
    private static readonly MailFolder Builds = new("builds", "Builds", null, false);
    private static readonly MailFolder Reports = new("reports", "Reports", null, false);
    private const string Sent = "sent";

    [Fact]
    public async Task WatchedFoldersResumeIndependentlyFromTheInboxAndEachOther()
    {
        // Arrange
        var folders = Substitute.For<IMailFoldersFeature>();
        folders.GetAsync(Builds.Id, default).Returns(Builds);
        folders.GetAsync(Reports.Id, default).Returns(Reports);
        folders.ReadChangesAsync(Builds.Id, "builds-old", default).Returns(Page(Builds.Id, "builds-new"));
        folders.ReadChangesAsync(Reports.Id, "reports-old", default).Returns(Page(Reports.Id, "reports-new"));
        await using var test = await CreateAsync(Inbox(), folders);
        await test.Mail.FolderSelection.SetWatchedAsync(Alias, Builds.Id, true, default);
        await test.Mail.FolderSelection.SetWatchedAsync(Alias, Reports.Id, true, default);
        await SaveFolderAsync(test, Builds.Id, "builds-old");
        await SaveFolderAsync(test, Reports.Id, "reports-old");

        // Act
        var outcome = await test.RunAsync(MailJobKinds.SyncInbox);

        // Assert
        Assert.Equal(["builds-new", "reports-new"], (await test.Folders.GetCursorsAsync(Alias, default)).Select(folder => folder.Cursor).Order());
        Assert.Equal("inbox-end", await test.Inbox.GetCursorAsync(Alias, default));
        Assert.Equal("builds-new", Assert.Single(test.Folders.Messages(Alias, Builds.Id)).Message.Id);
        Assert.Contains("2 folders synced", Assert.Single(outcome.Result.Summaries).Value);
    }

    [Fact]
    public async Task AFailedWatchedFolderKeepsItsLastCopyWithoutDiscardingOtherFolders()
    {
        // Arrange
        var folders = Substitute.For<IMailFoldersFeature>();
        folders.ReadChangesAsync(Builds.Id, "builds-old", default)
            .Returns(Task.FromException<MailFolderChanges>(new AccountProviderException(AccountProviderFailure.Transient)));
        folders.ReadChangesAsync(Reports.Id, null, default).Returns(Page(Reports.Id, "reports-new"));
        await using var test = await CreateAsync(Inbox(), folders);
        await test.Folders.WatchAsync(Alias, Builds, default);
        await test.Folders.WatchAsync(Alias, Reports, default);
        await SaveFolderAsync(test, Builds.Id, "builds-old");

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunAsync(MailJobKinds.SyncInbox));

        // Assert
        Assert.IsType<TransientJobException>(failure);
        var watched = await test.Mail.FolderSelection.GetWatchedAsync(Alias, default);
        Assert.Equal(InboxSyncStatus.Failed, watched.Single(folder => folder.Id == Builds.Id).Status);
        Assert.Equal("builds-old", Assert.Single(test.Folders.Messages(Alias, Builds.Id)).Message.Id);
        Assert.Equal("reports-new", Assert.Single(test.Folders.Messages(Alias, Reports.Id)).Message.Id);
    }

    [Fact]
    public async Task WatchingAFolderAgainDuringAReadRejectsTheChangesFromTheOldWatch()
    {
        // Arrange
        var folders = Substitute.For<IMailFoldersFeature>();
        await using var test = await CreateAsync(Inbox(), folders);
        await test.Folders.WatchAsync(Alias, Builds, default);
        await SaveFolderAsync(test, Builds.Id, "old-watch");
        folders.ReadChangesAsync(Builds.Id, "old-watch", default).Returns(async _ =>
        {
            await test.Folders.UnwatchAsync(Alias, Builds.Id, default);
            await test.Folders.WatchAsync(Alias, Builds, default);
            return Page(Builds.Id, "stale-response");
        });

        // Act
        await test.RunAsync(MailJobKinds.SyncInbox);

        // Assert
        Assert.Null(Assert.Single(await test.Folders.GetCursorsAsync(Alias, default)).Cursor);
        Assert.Empty(test.Folders.Messages(Alias, Builds.Id));
    }

    [Fact]
    public async Task AnExpiredSentCursorReplacesOnlyTheSentCopy()
    {
        // Arrange
        var folders = Substitute.For<IMailFoldersFeature>();
        folders.SentFolderId.Returns(Sent);
        folders.ReadChangesAsync(Sent, "sent-old", default)
            .Returns(Task.FromException<MailFolderChanges>(new AccountProviderException(AccountProviderFailure.CursorExpired)));
        folders.ReadChangesAsync(Sent, null, default).Returns(Page(Sent, "sent-reset"));
        await using var test = await CreateAsync(Inbox(), folders);
        await test.Folders.ApplySentAsync(Alias, Sent, new([new(Message("old-sent"), [Sent])], [], true, "sent-old", false),
            test.Fence, default);

        // Act
        var outcome = await test.RunAsync(MailJobKinds.SyncInbox);

        // Assert
        Assert.Equal("sent-reset", await test.Folders.GetSentCursorAsync(Alias, Sent, default));
        Assert.Equal("sent-reset", Assert.Single(test.Folders.Messages(Alias, Sent, sent: true)).Message.Id);
        Assert.Equal("inbox-message", Assert.Single(test.Inbox.Messages(Alias)).Id);
        Assert.Contains("Sent synced", Assert.Single(outcome.Result.Summaries).Value);
    }

    [Theory]
    [InlineData(AccountProviderFailure.NotFound)]
    [InlineData(AccountProviderFailure.Throttled)]
    public async Task ASentFailureKeepsTheSavedCopyAndOnlyRetriesRecoverableFailures(AccountProviderFailure reason)
    {
        // Arrange
        var folders = Substitute.For<IMailFoldersFeature>();
        folders.SentFolderId.Returns(Sent);
        folders.ReadChangesAsync(Sent, "sent-old", default)
            .Returns(Task.FromException<MailFolderChanges>(new AccountProviderException(reason)));
        await using var test = await CreateAsync(Inbox(), folders);
        await test.Folders.ApplySentAsync(Alias, Sent, new([new(Message("old-sent"), [Sent])], [], true, "sent-old", false),
            test.Fence, default);

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunAsync(MailJobKinds.SyncInbox));

        // Assert
        if (reason == AccountProviderFailure.Throttled)
            Assert.IsType<TransientJobException>(failure);
        else
            Assert.Null(failure);
        Assert.NotNull(test.Folders.SentError(Alias, Sent));
        Assert.Equal("sent-old", await test.Folders.GetSentCursorAsync(Alias, Sent, default));
        Assert.Equal("old-sent", Assert.Single(test.Folders.Messages(Alias, Sent, sent: true)).Message.Id);
    }

    private static IInboxChangesFeature Inbox()
    {
        var inbox = Substitute.For<IInboxChangesFeature>();
        inbox.ReadChangesAsync(null, false, default)
            .Returns(new InboxChanges([Message("inbox-message")], [], "inbox-end", false, true));
        return inbox;
    }

    private static MailFolderChanges Page(string id, string cursor) =>
        new([new(Message(cursor), [id])], [], cursor, false, true);

    private static async Task SaveFolderAsync(MailTestHost test, string folderId, string cursor)
    {
        var watch = (await test.Folders.GetCursorsAsync(Alias, default)).Single(folder => folder.FolderId == folderId);
        await test.Folders.ApplyAsync(Alias, folderId, watch.WatchId, new([new(Message(cursor), [folderId])], [], true, cursor, false),
            test.Fence, default);
    }
}
