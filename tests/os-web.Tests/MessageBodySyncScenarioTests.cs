using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Data;
using TayOs.Mail;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;
using static TayOs.Tests.Infrastructure.InboxDatabaseTest;
using FakeFolders = TayOs.Tests.MailFolderSyncScenarioTests.FakeFolders;

namespace TayOs.Tests;

/// <summary>
/// Saved plain-text bodies and Sent sync through <c>AddMail()</c>: conversation threads with sent replies, body backfill and
/// its states, owner and mailbox isolation, purging and stale sync fencing. Synthetic mail only; nothing is written to a
/// provider.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class MessageBodySyncScenarioTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static InboxMessage At(string id, string subject, double hoursAgo, string? conversation, string? sender = null) =>
        Message(id, subject) with
        {
            ReceivedAt = Now.AddHours(-hoursAgo), ConversationId = conversation, Sender = sender ?? $"Sender {id} <{id}@example.test>"
        };

    [PostgresFact]
    public async Task SentRepliesAndSavedBodiesFormOneConversationWithoutProviderReadsWhenOpened()
    {
        // Arrange
        await using var test = await CreateAsync(postgres);
        var folders = FakeFolders.Standard();
        folders.SentFolderId = "SENT";
        var bodies = new FakeBodies();
        test.Provider.Folders = _ => folders;
        test.Provider.MessageBodies = _ => bodies;
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        bodies.Texts["m1"] = "Hello,\r\n<b>Plan</b> attached\u200B.";
        bodies.Texts["s2"] = "Thanks, I'll review it.";
        bodies.Texts["solo"] = "";
        bodies.Failures["m3"] = AccountProviderFailure.Incomplete;
        folders.Add("SENT", At("s2", "Re: Plan", 2, "c1", "Alice <alice@example.test>"));
        var source = test.Alice.Mail.Threads;

        // Act
        await test.SeedAsync(test.OwnerId, alias, At("m1", "Plan", 3, "c1"), At("m3", "Re: Plan", 1, "c1"), At("solo", "Solo", 2.5, null));
        var readsWhenSynced = bodies.Reads.ToArray();
        var list = await source.ListRecentThreadsAsync(new MessageThreadQuery(), default);
        var plan = Assert.Single(list.Threads, t => t.Subject == "Re: Plan");
        var thread = Assert.IsType<MessageThread>(await source.ReadThreadAsync(plan.Key, default));
        var solo = Assert.Single((await source.ReadThreadAsync(Assert.Single(list.Threads, t => t.Subject == "Solo").Key, default))!.Messages);
        var readsWhenOpened = bodies.Reads.Count;
        // A retry reads nothing again until a failed read is due; a new message whose read is throttled is pending.
        bodies.Failures["m4"] = AccountProviderFailure.Throttled;
        test.Provider.Deliver(mailbox, At("m4", "Re: Plan", 0.5, "c1"));
        await test.SyncAsync(test.OwnerId, alias);
        var retried = Assert.IsType<MessageThread>(await source.ReadThreadAsync(plan.Key, default));

        // Assert
        Assert.Equal(["m3", "s2", "solo", "m1"], readsWhenSynced);
        Assert.Equal([("Sender m1", false), ("Alice", true), ("Sender m3", false)], plan.Messages.Select(m => (m.Sender, m.IsFromOwner)));
        // Lists never load bodies.
        Assert.All(list.Threads.SelectMany(t => t.Messages), m => Assert.Equal((ThreadMessageBodyState.NotLoaded, (string?)null), (m.BodyState, m.Body)));
        Assert.Equal([
                (ThreadMessageBodyState.Saved, "Hello,\n<b>Plan</b> attached."),
                (ThreadMessageBodyState.Saved, "Thanks, I'll review it."),
                (ThreadMessageBodyState.Failed, null)],
            thread.Messages.Select(m => (m.BodyState, m.Body)));
        Assert.Equal("Preview of Re: Plan", thread.Messages[2].Text);
        // A saved empty body is distinguishable from a missing one; a message without a conversation ID is its own thread.
        Assert.Equal((ThreadMessageBodyState.Saved, ""), (solo.BodyState, solo.Body));
        Assert.Equal(4, readsWhenOpened);
        // Sent stays out of the Inbox copy that triage, briefings and cleanup read.
        Assert.DoesNotContain(await test.Alice.Mail.Content.ReadMessagesAsync(alias, 50, default),
            m => m.ProviderMessageId == "s2");
        Assert.DoesNotContain((await test.Inbox.GetOverviewAsync(new InboxQuery(), default)).Groups.SelectMany(g => g.Messages),
            m => m.MessageId == "s2");
        Assert.Equal(["m3", "s2", "solo", "m1", "m4"], bodies.Reads);
        Assert.Equal([ThreadMessageBodyState.Saved, ThreadMessageBodyState.Saved, ThreadMessageBodyState.Failed, ThreadMessageBodyState.Pending],
            retried.Messages.Select(m => m.BodyState));
        Assert.Equal(["m1", "m3", "s2", "solo"], await BodiesAsync(test));
    }

    [PostgresFact]
    public async Task ProviderIdsThatCollideAcrossMailboxesAndOwnersKeepTheirOwnBodies()
    {
        // Arrange
        await using var test = await CreateAsync(postgres);
        Dictionary<string, FakeBodies> byAccount = new(StringComparer.Ordinal)
        {
            ["work"] = new() { Texts = { ["same"] = "Work text" } },
            ["home"] = new() { Texts = { ["same"] = "Home text" } },
            ["bob"] = new() { Texts = { ["same"] = "Bob text" } },
        };
        test.Provider.MessageBodies = context => byAccount[ProviderAccountKey.For(context).ProviderAccountId];
        var (work, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Graph, "work");
        var (home, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "home");
        var (bob, _) = await test.ConnectAsync(test.OtherOwnerId, ConnectedAccountProviders.Google, "bob");
        await test.SeedAsync(test.OwnerId, work, At("same", "Work", 1, "c"));
        await test.SeedAsync(test.OwnerId, home, At("same", "Home", 2, "c"));
        await test.SeedAsync(test.OtherOwnerId, bob, At("same", "Bob", 1, "c"));
        var source = test.Alice.Mail.Threads;

        // Act
        var threads = (await source.ListRecentThreadsAsync(new MessageThreadQuery(), default)).Threads;

        // Assert
        Assert.Equal(2, threads.Count);
        foreach (var (subject, text) in new[] { ("Work", "Work text"), ("Home", "Home text") })
        {
            var thread = await source.ReadThreadAsync(Assert.Single(threads, t => t.Subject == subject).Key, default);
            Assert.Equal(text, Assert.Single(thread!.Messages).Body);
        }
        var bobThread = Assert.Single((await test.Bob.Mail.Threads.ListRecentThreadsAsync(new(), default)).Threads);
        Assert.Null(await source.ReadThreadAsync(bobThread.Key, default));
        Assert.Equal("Bob text", Assert.Single((await test.Bob.Mail.Threads.ReadThreadAsync(bobThread.Key, default))!.Messages).Body);
    }

    [PostgresFact]
    public async Task BodiesArePurgedWhenMessagesLeaveEverySyncedFolderAndStaleReadsDontRecreateThem()
    {
        // Arrange
        await using var test = await CreateAsync(postgres);
        var folders = FakeFolders.Standard();
        folders.SentFolderId = "SENT";
        var bodies = new FakeBodies { Texts = { ["m1"] = "Inbox", ["a1"] = "Archived", ["s1"] = "Sent", ["a2"] = "Late", ["m2"] = "Raced" } };
        test.Provider.Folders = _ => folders;
        test.Provider.MessageBodies = _ => bodies;
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        var selection = test.Alice.Mail.FolderSelection;
        var watched = await selection.SetWatchedAsync(alias, "archive", true, default);
        folders.Add("archive", At("a1", "Archived", 3, null));
        folders.Add("SENT", At("s1", "Sent", 2, null));
        await test.SeedAsync(test.OwnerId, alias, At("m1", "Inbox", 1, null));

        // Act
        var saved = await BodiesAsync(test);
        test.Provider.RemoveFromInbox(mailbox, "m1");
        folders.Remove("SENT", "s1");
        await test.SyncAsync(test.OwnerId, alias);
        var afterLeaving = await BodiesAsync(test);
        var unwatched = await selection.SetWatchedAsync(alias, "archive", false, default);
        var afterUnwatching = await BodiesAsync(test);
        // A folder unwatched while its message's body is read: the read is dropped, not saved.
        var rewatched = await selection.SetWatchedAsync(alias, "archive", true, default);
        folders.Add("archive", At("a2", "Late", 1, null));
        bodies.BeforeRead = async id =>
        {
            if (id == "a2") await selection.SetWatchedAsync(alias, "archive", false, default);
        };
        await test.SyncAsync(test.OwnerId, alias);
        var afterUnwatchedRead = await BodiesAsync(test);
        // A reconnect during a read supersedes the sync's grant, so nothing it read is saved.
        bodies.BeforeRead = id => id == "m2"
            ? InboxSyncScenarioTests.ReconnectAsync(test, alias, "alice", "synthetic-access-alice", DateTimeOffset.UtcNow.AddHours(1))
            : Task.CompletedTask;
        test.Provider.Deliver(mailbox, At("m2", "Raced", 0.5, null));
        var superseded = await Record.ExceptionAsync(() => test.SyncAsync(test.OwnerId, alias));
        var afterSupersededRead = await BodiesAsync(test);
        bodies.BeforeRead = null;
        await test.SyncAsync(test.OwnerId, alias);
        var afterRetry = await BodiesAsync(test);
        // Removing the account removes its bodies.
        await test.Alice.AccountConnections().RemoveAsync(alias, default);

        // Assert
        Assert.Equal((MailFolderWatchResult.Saved, MailFolderWatchResult.Saved, MailFolderWatchResult.Saved),
            (watched, unwatched, rewatched));
        Assert.Equal(["a1", "m1", "s1"], saved);
        Assert.Equal(["a1"], afterLeaving);
        Assert.Empty(afterUnwatching);
        Assert.Contains("a2", bodies.Reads);
        Assert.Empty(afterUnwatchedRead);
        Assert.IsType<TransientJobException>(superseded);
        Assert.Empty(afterSupersededRead);
        Assert.Equal(["m2"], afterRetry);
        Assert.Empty(await BodiesAsync(test));
    }

    [PostgresFact]
    public async Task BodiesAreHiddenAndPurgedOnceTheAccountCanNoLongerReadMail()
    {
        // Arrange
        await using var test = await CreateAsync(postgres);
        var bodies = new FakeBodies { Texts = { ["m1"] = "Kept text" } };
        test.Provider.MessageBodies = _ => bodies;
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        var (bob, _) = await test.ConnectAsync(test.OtherOwnerId, ConnectedAccountProviders.Google, "bob");
        await test.SeedAsync(test.OwnerId, alias, At("m1", "Saved", 1, null));
        await test.SeedAsync(test.OtherOwnerId, bob, At("m1", "Bob's", 1, null));
        await using (var db = test.Factory.CreateDbContext())
        {
            await db.Database.ExecuteSqlAsync($"""DELETE FROM google.accounts WHERE "OwnerId" = {test.OwnerId} AND "Alias" = {alias}""");
        }
        var source = test.Alice.Mail.Threads;

        // Act
        // The disconnected source keeps its saved conversation, but not its full text.
        var thread = Assert.Single((await source.ListRecentThreadsAsync(new(), default)).Threads);
        var message = Assert.Single((await source.ReadThreadAsync(thread.Key, default))!.Messages);
        foreach (var policy in test.System.GetServices<IRetentionPolicy>())
        {
            await policy.PruneAsync(DateTimeOffset.UtcNow, default);
        }

        // Assert
        Assert.Equal((ThreadMessageBodyState.Unavailable, (string?)null, "Preview of Saved"), (message.BodyState, message.Body, message.Text));
        // Only Bob's body remains.
        Assert.Equal(["m1"], await BodiesAsync(test));
        Assert.Equal("Kept text", Assert.Single((await test.Bob.Mail.Threads.ReadThreadAsync(
            Assert.Single((await test.Bob.Mail.Threads.ListRecentThreadsAsync(new(), default)).Threads).Key,
            default))!.Messages).Body);
    }

    [PostgresFact]
    public async Task SentMessagesAlsoInTheInboxStayOwnedAndSurviveLeavingIt()
    {
        // Arrange
        await using var test = await CreateAsync(postgres);
        var folders = FakeFolders.Standard();
        folders.SentFolderId = "SENT";
        var bodies = new FakeBodies { Texts = { ["m1"] = "Original", ["self"] = "Note to self" } };
        test.Provider.Folders = _ => folders;
        test.Provider.MessageBodies = _ => bodies;
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        // A watched folder makes Inbox removals hand off before they're discarded.
        var watched = await test.Alice.Mail.FolderSelection.SetWatchedAsync(alias, "archive", true, default);
        folders.Add("SENT", At("self", "Plan", 1, "c1", "Alice <alice@example.test>"));
        await test.SeedAsync(test.OwnerId, alias, At("m1", "Plan", 2, "c1"), At("self", "Plan", 1, "c1", "Alice <alice@example.test>"));
        var source = test.Alice.Mail.Threads;

        // Act
        var before = Assert.Single((await source.ListRecentThreadsAsync(new(), default)).Threads);
        test.Provider.RemoveFromInbox(mailbox, "self");
        await test.SyncAsync(test.OwnerId, alias);
        await test.SyncAsync(test.OwnerId, alias);

        // Assert
        Assert.Equal(MailFolderWatchResult.Saved, watched);
        Assert.Equal([("Sender m1", false), ("Alice", true)], before.Messages.Select(m => (m.Sender, m.IsFromOwner)));
        Assert.Equal(["m1", "self"], await BodiesAsync(test));
        var thread = Assert.Single((await source.ListRecentThreadsAsync(new(), default)).Threads);
        var messages = (await source.ReadThreadAsync(thread.Key, default))!.Messages;
        Assert.Equal([("Sender m1", false, "Original"), ("Alice", true, "Note to self")], messages.Select(m => (m.Sender, m.IsFromOwner, m.Body)));
    }

    private static async Task<string[]> BodiesAsync(InboxDatabaseTest test)
    {
        await using var db = test.Factory.CreateDbContext();
        return await db.Database.SqlQuery<string>($"""SELECT "ProviderMessageId" AS "Value" FROM mail.message_bodies ORDER BY 1""")
            .ToArrayAsync();
    }

    private sealed class FakeBodies : IMessageBodyFeature
    {
        public Dictionary<string, string> Texts { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, AccountProviderFailure> Failures { get; } = new(StringComparer.Ordinal);
        public List<string> Reads { get; } = [];
        public Func<string, Task>? BeforeRead { get; set; }

        public async Task<ConversationMessage> ReadBodyAsync(string messageId, ProviderRequestCheck authorize, CancellationToken ct)
        {
            await authorize(ct);
            Reads.Add(messageId);
            if (BeforeRead is { } before) await before(messageId);
            await authorize(ct);
            if (Failures.TryGetValue(messageId, out var failure)) throw new AccountProviderException(failure);
            return Texts.TryGetValue(messageId, out var text)
                ? new ConversationMessage(messageId, Now, "", "", text)
                : throw new AccountProviderException(AccountProviderFailure.NotFound);
        }
    }
}
