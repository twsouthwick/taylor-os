using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Accounts;
using TayOs.Models;
using TayOs.Services;
using Xunit;
using static TayOs.Mail.Tests.MailTestHost;

namespace TayOs.Mail.Tests;

[Trait("Category", "Unit")]
public sealed class MessageBodySyncTests
{
    [Fact]
    public async Task AnUnreachableBodyRecordsFailureAndTheNextSyncSavesOlderMail()
    {
        // Arrange
        var reader = new BodyReader();
        await using var test = await CreateAsync(inbox: Inbox(), bodyReader: reader, time: new FakeTimeProvider(Now));
        test.Bodies.Schedule(Alias, "new", "old");
        await test.RunAsync(MailJobKinds.SyncInbox);
        var readsAfterFirstSync = reader.Reads.ToArray();
        test.Bodies.Schedule(Alias, "old");

        // Act
        var outcome = await test.RunAsync(MailJobKinds.SyncInbox);

        // Assert
        Assert.Equal(["new"], readsAfterFirstSync);
        Assert.Equal(["new", "old"], reader.Reads);
        Assert.Equal(new("new", MessageBodyStatus.Failed), test.Bodies.Reads[(Alias, "new")]);
        Assert.Equal(new("old", MessageBodyStatus.Saved, "Older"), test.Bodies.Reads[(Alias, "old")]);
        Assert.Equal(test.Revision, test.Bodies.LastFence?.GrantRevision);
        Assert.Contains("1 message text saved", Assert.Single(outcome.Result.Summaries).Value);
    }

    [Fact]
    public async Task AChangedGrantStopsBeforeSendingABodyRead()
    {
        // Arrange
        var reader = new BodyReader();
        await using var test = await CreateAsync(inbox: Inbox(), bodyReader: reader, time: new FakeTimeProvider(Now));
        test.Bodies.Schedule(Alias, "old");
        test.Bodies.CheckResult = InboxWriteResult.ConnectionChanged;

        // Act
        var error = await Record.ExceptionAsync(() => test.RunAsync(MailJobKinds.SyncInbox));

        // Assert
        Assert.IsAssignableFrom<JobFailureException>(error);
        Assert.Empty(reader.Reads);
        Assert.Empty(test.Bodies.Reads);
    }

    private static IInboxChangesFeature Inbox()
    {
        var inbox = Substitute.For<IInboxChangesFeature>();
        inbox.ReadChangesAsync(Arg.Any<string?>(), false, Arg.Any<CancellationToken>())
            .Returns(new InboxChanges([Message("new"), Message("old")], [], "cursor", false, true));
        return inbox;
    }

    private sealed class BodyReader : IMessageBodyFeature
    {
        public List<string> Reads { get; } = [];

        public async Task<ConversationMessage> ReadBodyAsync(string messageId, ProviderRequestCheck authorize, CancellationToken ct)
        {
            await authorize(ct);
            Reads.Add(messageId);
            return messageId == "new" ? throw new HttpRequestException("Synthetic network failure.")
                : new ConversationMessage(messageId, Now, "", "", "Older");
        }
    }
}
