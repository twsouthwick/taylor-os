using NSubstitute;
using TayOs.Accounts;
using TayOs.Models;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;
using static TayOs.Mail.Tests.MailTestHost;

namespace TayOs.Mail.Tests;

/// <summary>
/// The body backfill an Inbox sync runs after its folders: which missing bodies it reads, how each provider outcome is
/// recorded and when it stops. Synced messages and saved bodies are held in an in-memory store; nothing is written to a
/// provider.
/// </summary>
[Trait("Category", "Unit")]
public sealed class MessageBodySyncTests
{
    [Fact]
    public async Task MissingBodiesAreReadNewestFirstAndEachOutcomeIsSaved()
    {
        // Arrange
        var reader = new FakeBodies
        {
            Texts = { ["m1"] = "Hello,\r\nPlan attached.", ["s2"] = "Thanks, I'll review it.", ["solo"] = "", ["moved"] = "Other" },
            Failures = { ["m3"] = AccountProviderFailure.Incomplete },
            Renamed = { "moved" }
        };
        await using var test = await CreateSyncAsync(reader);
        test.Bodies.Sync(Alias, ("m1", Now.AddHours(-3)), ("solo", Now.AddHours(-2.5)), ("s2", Now.AddHours(-2)),
            ("m3", Now.AddHours(-1)), ("moved", Now.AddMinutes(-30)), ("gone", Now.AddMinutes(-10)));

        // Act
        var outcome = await test.RunAsync(MailJobKinds.SyncInbox);

        // Assert
        Assert.Equal(["gone", "moved", "m3", "s2", "solo", "m1"], reader.Reads);
        Assert.Equal(new Dictionary<string, (MessageBodyStatus, string?)>
        {
            ["gone"] = (MessageBodyStatus.NotFound, null),
            ["moved"] = (MessageBodyStatus.Failed, null),
            ["m3"] = (MessageBodyStatus.Failed, null),
            ["s2"] = (MessageBodyStatus.Saved, "Thanks, I'll review it."),
            ["solo"] = (MessageBodyStatus.Saved, ""),
            ["m1"] = (MessageBodyStatus.Saved, "Hello,\r\nPlan attached.")
        }, test.Bodies.Bodies(Alias).ToDictionary(pair => pair.Key, pair => (pair.Value.Status, pair.Value.Text)));
        Assert.Contains("3 message texts saved", Assert.Single(outcome.Result.Summaries).Value);
    }

    [Fact]
    public async Task AThrottledReadStopsTheBackfillAndLeavesTheRestPending()
    {
        // Arrange
        var reader = new FakeBodies { Texts = { ["older"] = "Older" }, Failures = { ["newer"] = AccountProviderFailure.Throttled } };
        await using var test = await CreateSyncAsync(reader);
        test.Bodies.Sync(Alias, ("newer", Now), ("older", Now.AddHours(-1)));

        // Act
        await test.RunAsync(MailJobKinds.SyncInbox);

        // Assert
        Assert.Equal(["newer"], reader.Reads);
        Assert.Empty(test.Bodies.Bodies(Alias));
        Assert.Equal(["newer", "older"], await test.Bodies.ListPendingAsync(Alias, 10, default));
    }

    [Fact]
    public async Task AnUnreachableBodyCountsAsAFailedAttemptAndDoesntBlockOlderMessages()
    {
        // Arrange
        var reader = new FakeBodies { Texts = { ["old"] = "Older" }, Unreachable = { "new" } };
        await using var test = await CreateSyncAsync(reader);
        test.Bodies.Sync(Alias, ("new", Now), ("old", Now.AddHours(-1)));
        await test.RunAsync(MailJobKinds.SyncInbox);

        // Act
        await test.RunAsync(MailJobKinds.SyncInbox);

        // Assert
        Assert.Equal(["new", "old"], reader.Reads);
        var saved = test.Bodies.Bodies(Alias);
        Assert.Equal((MessageBodyStatus.Failed, 1), (saved["new"].Status, saved["new"].Attempts));
        Assert.Equal((MessageBodyStatus.Saved, "Older"), (saved["old"].Status, saved["old"].Text));
    }

    [Fact]
    public async Task AFailedReadNeverReplacesASavedBody()
    {
        // Arrange
        var reader = new FakeBodies { Failures = { ["m1"] = AccountProviderFailure.Incomplete } };
        await using var test = await CreateSyncAsync(reader);
        test.Bodies.Sync(Alias, ("m1", Now));
        await test.Bodies.SaveAsync(Alias, [new("m1", MessageBodyStatus.Saved, "Saved text")], test.Fence, default);
        test.Bodies.MakeDue(Alias, "m1");

        // Act
        await test.RunAsync(MailJobKinds.SyncInbox);

        // Assert
        Assert.Equal(["m1"], reader.Reads);
        Assert.Equal((MessageBodyStatus.Saved, "Saved text"), (test.Bodies.Bodies(Alias)["m1"].Status, test.Bodies.Bodies(Alias)["m1"].Text));
    }

    [Fact]
    public async Task AReconnectDuringTheBackfillKeepsTheBodiesAlreadyReadAndAsksForAReconnect()
    {
        // Arrange
        var reader = new FakeBodies { Texts = { ["m1"] = "Read first" }, Failures = { ["m0"] = AccountProviderFailure.ReconnectRequired } };
        await using var test = await CreateSyncAsync(reader);
        test.Bodies.Sync(Alias, ("m1", Now), ("m0", Now.AddHours(-1)), ("older", Now.AddHours(-2)));

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunAsync(MailJobKinds.SyncInbox));

        // Assert
        Assert.IsType<JobReconnectException>(failure);
        Assert.Equal(["m1", "m0"], reader.Reads);
        Assert.Equal("Read first", Assert.Single(test.Bodies.Bodies(Alias)).Value.Text);
        Assert.Equal(InboxSyncStatus.Reconnect, test.Inbox.Failures[Alias].Status);
    }

    [Fact]
    public async Task AGrantSupersededDuringABodyReadSavesNothingTheSyncRead()
    {
        // Arrange
        var reader = new FakeBodies { Texts = { ["m1"] = "First", ["m2"] = "Raced" } };
        await using var test = await CreateSyncAsync(reader);
        reader.BeforeRead = id =>
        {
            if (id == "m2")
                test.Bodies.CheckFence = _ => InboxWriteResult.ConnectionChanged;
        };
        test.Bodies.Sync(Alias, ("m1", Now), ("m2", Now.AddHours(-1)));

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunAsync(MailJobKinds.SyncInbox));

        // Assert
        Assert.Equal("connection_changed", Assert.IsType<TransientJobException>(failure).ErrorCode);
        Assert.Equal(["m1", "m2"], reader.Reads);
        Assert.Empty(test.Bodies.Bodies(Alias));
    }

    private static Task<MailTestHost> CreateSyncAsync(FakeBodies reader)
    {
        var inbox = Substitute.For<IInboxChangesFeature>();
        inbox.ReadChangesAsync(Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new InboxChanges([], [], "cursor", false, true));
        return CreateAsync(inbox, bodies: reader);
    }

    /// <summary>
    /// Scripted provider body reads. Each read runs the sync's fence check before and after it, as provider features do.
    /// A message in <see cref="Renamed"/> comes back under another id.
    /// </summary>
    private sealed class FakeBodies : IMessageBodyFeature
    {
        public Dictionary<string, string> Texts { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, AccountProviderFailure> Failures { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Unreachable { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Renamed { get; } = new(StringComparer.Ordinal);
        public List<string> Reads { get; } = [];
        public Action<string>? BeforeRead { get; set; }

        public async Task<ConversationMessage> ReadBodyAsync(string messageId, ProviderRequestCheck authorize, CancellationToken ct)
        {
            await authorize(ct);
            Reads.Add(messageId);
            BeforeRead?.Invoke(messageId);
            await authorize(ct);
            if (Failures.TryGetValue(messageId, out var failure))
                throw new AccountProviderException(failure);
            if (Unreachable.Contains(messageId))
                throw new HttpRequestException("Synthetic network failure.");
            return Texts.TryGetValue(messageId, out var text)
                ? new ConversationMessage(Renamed.Contains(messageId) ? "other-id" : messageId, Now, "", "", text)
                : throw new AccountProviderException(AccountProviderFailure.NotFound);
        }
    }
}
