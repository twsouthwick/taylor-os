using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;
using static TayOs.Tests.Infrastructure.InboxDataTest;

namespace TayOs.Tests;

/// <summary>
/// <see cref="InboxStore"/> behavior that needs PostgreSQL: owner isolation, paging and filtering, write fences and
/// transaction rollback. Database-free contracts are in <c>TayOs.Data.Tests</c>.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class InboxStoreDatabaseTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task TodayOnlyTracksSourcesThatHaveMailAccess()
    {
        await using var test = await CreateAsync(postgres);
        var mailbox = await test.ConnectAsync(test.OwnerId, "google", "mail");
        Assert.Equal("connected", await test.Accounts(test.OwnerId).SaveAsync("graph", null,
            new("calendar", "Calendar only"), new("synthetic-access", "synthetic-refresh", Received.AddHours(1), "synthetic-client"),
            default, capabilities: ConnectedAccountCapabilities.Calendar));
        var today = await test.Inbox.GetTodayAsync(test.OwnerId, default);

        Assert.Equal(mailbox, Assert.Single(today.Mailboxes).Alias);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DismissalAndUndoAreScopedToTheCurrentSavedMessage(bool notForMe)
    {
        var disposition = notForMe ? InboxDisposition.NotForMe : InboxDisposition.Handled;
        await using var test = await CreateAsync(postgres);
        var alias = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        var otherAlias = await test.ConnectAsync(test.OtherOwnerId, "google", "bob-gmail");
        var message = Message("same", "Please verify", isRead: false);
        await test.SeedAsync(test.OwnerId, alias, message);
        await test.SeedAsync(test.OtherOwnerId, otherAlias, message);
        await test.ClassifyAsync(test.OwnerId, alias, ("same", MailCategory.Verify, MailSuggestion.Archive));
        await test.ClassifyAsync(test.OtherOwnerId, otherAlias, ("same", MailCategory.Read, MailSuggestion.Keep));
        var saved = Assert.Single((await test.Inbox.GetTodayAsync(test.OwnerId, default)).NeedsYou.Messages);
        Assert.Null(await test.Inbox.DismissAsync(test.OtherOwnerId, alias, "same", saved.ContentVersion, disposition, default));

        var undo = Assert.IsType<InboxAttentionUndo>(await test.Inbox.DismissAsync(test.OwnerId, alias, "same", saved.ContentVersion, disposition, default));
        var dismissed = await test.Inbox.GetOverviewAsync(test.OwnerId, default);
        Assert.Equal(0, dismissed.NeedsYouTotal);
        Assert.Empty(dismissed.Group(InboxGroup.SuggestedCleanup).Messages);
        Assert.False(Assert.Single(dismissed.Group(InboxGroup.LeftAlone).Messages).IsRead);
        if (notForMe)
        {
            await test.ClassifyAsync(test.OwnerId, alias, ("same", MailCategory.Reply, MailSuggestion.Delete));
            Assert.Equal(0, (await test.Inbox.GetTodayAsync(test.OwnerId, default)).NeedsYou.Total);
        }
        Assert.False(await test.Inbox.UndoDismissalAsync(test.OtherOwnerId, undo, default));
        Assert.True(await test.Inbox.UndoDismissalAsync(test.OwnerId, undo, default));
        Assert.Equal(MailCategory.Verify, Assert.Single((await test.Inbox.GetTodayAsync(test.OwnerId, default)).NeedsYou.Messages).Attention);
        Assert.Single((await test.Inbox.GetTodayAsync(test.OtherOwnerId, default)).NeedsYou.Messages);

        var stale = Assert.IsType<InboxAttentionUndo>(await test.Inbox.DismissAsync(test.OwnerId, alias, "same", saved.ContentVersion, disposition, default));
        await test.SeedAsync(test.OwnerId, alias, message with { Preview = "A new request." });
        Assert.False(await test.Inbox.UndoDismissalAsync(test.OwnerId, stale, default));
        Assert.Null(await test.Inbox.DismissAsync(test.OwnerId, alias, "same", saved.ContentVersion, disposition, default));
    }

    [PostgresFact]
    public async Task OwnersNeverSeeEachOthersMessagesCursorsOrClassifications()
    {
        await using var test = await CreateAsync(postgres);
        var aliceAlias = await test.ConnectAsync(test.OwnerId, "google", "same-provider-subject");
        var bobAlias = await test.ConnectAsync(test.OtherOwnerId, "google", "same-provider-subject");
        await test.SeedAsync(test.OwnerId, aliceAlias, Message("shared-id", "Alice's message"));
        await test.SeedAsync(test.OtherOwnerId, bobAlias, Message("shared-id", "Bob's message"), Message("bob-only", "Bob only"));

        var alice = await test.Inbox.GetOverviewAsync(test.OwnerId, default);
        Assert.Equal(aliceAlias, Assert.Single(alice.Mailboxes).Alias);
        Assert.Equal("Alice's message", Assert.Single(alice.Messages).Subject);
        Assert.Null(await test.Inbox.GetCursorAsync(test.OwnerId, bobAlias, default));
        Assert.NotNull(await test.Inbox.GetCursorAsync(test.OtherOwnerId, bobAlias, default));
        Assert.False(await test.Inbox.SetHandledAsync(test.OwnerId, bobAlias, "bob-only", true, default));
        Assert.Empty(await test.Inbox.ReadMessagesAsync(test.OwnerId, bobAlias, 10, default));
        Assert.Equal(["Alice's message"], (await test.Inbox.ReadMessagesAsync(test.OwnerId, null, 10, default)).Select(m => m.Subject));

        // Alice's scope can't save classifications for Bob's messages, even with their exact IDs.
        var bobMessages = await test.Inbox.ReadMessagesAsync(test.OtherOwnerId, bobAlias, 10, default);
        await test.Inbox.SaveAsync(test.OwnerId, null,
            bobMessages.Select(m => new MailClassification(m.Id, m.Subject, MailCategory.Reply, "x", MailSuggestion.Delete)).ToList(), default);
        Assert.All((await test.Inbox.GetOverviewAsync(test.OtherOwnerId, default)).Messages, m =>
        {
            Assert.Null(m.Attention);
            Assert.Null(m.HandledAtUtc);
        });

        // A job queued by one owner cannot target another owner's connection.
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Queue.EnqueueAsync(test.OwnerId,
            new TabWorkRequest("steal", "mail", "Sync", Kind: JobKind.SyncInbox, ConnectionAlias: bobAlias), replaySafe: true, default));
    }

    [PostgresFact]
    public async Task OverviewFiltersAndSortsBeforeLimitingAndPagesThroughOlderMessages()
    {
        await using var test = await CreateAsync(postgres);
        var gmail = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        var outlook = await test.ConnectAsync(test.OwnerId, "graph", "alice-outlook");
        InboxMessage At(string id, string subject, int minutes, bool isRead = false) =>
            Message(id, subject, isRead) with { ReceivedAt = Received.AddMinutes(minutes) };
        await test.SeedAsync(test.OwnerId, gmail, At("old", "Old invoice", 1), At("n1", "Newer 1", 10), At("n2", "Newer 2", 11),
            At("n3", "Newer 3", 12, isRead: true), At("pct", "100% off_today", 13));
        await test.SeedAsync(test.OwnerId, outlook, At("o1", "Outlook note", 0));
        await test.ClassifyAsync(test.OwnerId, gmail, ("old", MailCategory.Reply, MailSuggestion.Keep));

        var page = await test.Inbox.GetOverviewAsync(test.OwnerId, new InboxQuery(Limits: new Dictionary<InboxGroup, int> { [InboxGroup.LeftAlone] = 2 }), default);
        var leftAlone = page.Group(InboxGroup.LeftAlone);
        Assert.Equal((5, true), (leftAlone.Total, leftAlone.HasMore));
        Assert.Equal(["pct", "n3"], leftAlone.Messages.Select(m => m.MessageId));
        // The oldest message still reaches Needs you, and the other mailbox isn't crowded out by newer mail.
        Assert.Equal(["old"], page.Group(InboxGroup.NeedsYou).Messages.Select(m => m.MessageId));
        Assert.Equal(1, page.NeedsYouTotal);
        Assert.Equal(["o1"], (await test.Inbox.GetOverviewAsync(test.OwnerId, new InboxQuery(Mailbox: outlook,
            Limits: new Dictionary<InboxGroup, int> { [InboxGroup.LeftAlone] = 1 }), default)).Messages.Select(m => m.MessageId));

        var next = await test.Inbox.GetOverviewAsync(test.OwnerId, new InboxQuery(Limits: new Dictionary<InboxGroup, int> { [InboxGroup.LeftAlone] = 4 }), default);
        Assert.Equal(["pct", "n3", "n2", "n1"], next.Group(InboxGroup.LeftAlone).Messages.Select(m => m.MessageId));
        Assert.Equal(["o1", "old"], (await test.Inbox.GetOverviewAsync(test.OwnerId, new InboxQuery(Sort: InboxSort.Oldest,
            Limits: new Dictionary<InboxGroup, int> { [InboxGroup.LeftAlone] = 1 }), default)).Messages.Select(m => m.MessageId).Order());

        // Search runs in the database and treats % and _ literally.
        Assert.Equal(["pct"], (await test.Inbox.GetOverviewAsync(test.OwnerId, new InboxQuery(Search: "0% OFF_"), default)).Messages.Select(m => m.MessageId));
        Assert.Empty((await test.Inbox.GetOverviewAsync(test.OwnerId, new InboxQuery(Search: "1_0"), default)).Messages);
        Assert.DoesNotContain("n3", (await test.Inbox.GetOverviewAsync(test.OwnerId, new InboxQuery(UnreadOnly: true), default)).Messages.Select(m => m.MessageId));
    }

    [PostgresFact]
    public async Task ASnapshotThenIncrementalChangesKeepTaylorOsStateUntilContentChanges()
    {
        await using var test = await CreateAsync(postgres);
        var alias = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        Assert.Equal((InboxWriteResult.Saved, 3, 0, 0), Counts(await test.ApplyAsync(test.OwnerId, alias,
            new([Message("a", "Invoice"), Message("b", "Lunch?"), Message("c", "Newsletter")], [], true, "cursor-1", false))));
        Assert.True(await test.Inbox.SetHandledAsync(test.OwnerId, alias, "a", true, default));
        await test.ClassifyAsync(test.OwnerId, alias, ("b", MailCategory.Reply, MailSuggestion.Keep), ("c", MailCategory.None, MailSuggestion.Archive));

        Assert.Equal((InboxWriteResult.Saved, 1, 1, 1), Counts(await test.ApplyAsync(test.OwnerId, alias,
            new([Message("d", "New request"), Message("b", "Lunch moved")], ["c"], false, "cursor-2", false))));

        var messages = (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.ToDictionary(m => m.MessageId);
        Assert.Equal(["a", "b", "d"], messages.Keys.Order());
        Assert.NotNull(messages["a"].HandledAtUtc);
        Assert.Equal(("Lunch moved", null), (messages["b"].Subject, messages["b"].Attention));
        Assert.Equal("cursor-2", await test.Inbox.GetCursorAsync(test.OwnerId, alias, default));
        var mailbox = Assert.Single((await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Mailboxes);
        Assert.Equal(InboxSyncStatus.Succeeded, mailbox.Status);
        Assert.NotNull(mailbox.LastSuccessAtUtc);

        // A full snapshot removes messages it doesn't list and counts a cursor reset.
        Assert.Equal((InboxWriteResult.Saved, 0, 0, 1), Counts(await test.ApplyAsync(test.OwnerId, alias,
            new([Message("a", "Invoice"), Message("d", "New request")], [], true, "cursor-3", true))));
        Assert.Equal(["a", "d"], (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.Select(m => m.MessageId).Order());
        Assert.Equal(1, (await test.ReadStateAsync(test.OwnerId, alias)).CursorResets);
    }

    [PostgresFact]
    public async Task AThreadIsReadOwnerScopedNewestCappedAndOldestFirst()
    {
        await using var test = await CreateAsync(postgres);
        var alias = await test.ConnectAsync(test.OwnerId, "graph", "alice-outlook");
        var bobAlias = await test.ConnectAsync(test.OtherOwnerId, "graph", "bob-outlook");
        InboxMessage At(string id, string subject, int minutes, string? thread) =>
            Message(id, subject) with { ReceivedAt = Received.AddMinutes(minutes), ConversationId = thread };
        await test.SeedAsync(test.OwnerId, alias, At("t1", "Plan", 1, "conv"), At("t2", "Re: Plan", 2, "conv"),
            At("t3", "Re: Plan", 3, "conv"), At("solo", "Solo", 4, null), At("other", "Other", 5, "other-conv"));
        await test.SeedAsync(test.OtherOwnerId, bobAlias, At("b1", "Bob's reply", 6, "conv"));

        var thread = Assert.IsAssignableFrom<IReadOnlyList<MailContent>>(await test.Inbox.ReadThreadAsync(test.OwnerId, alias, "t1", 2, default));
        Assert.Equal(["Re: Plan", "Re: Plan"], thread.Select(m => m.Subject));
        Assert.EndsWith(":t3", thread[1].Id);
        Assert.Equal(["Solo"], (await test.Inbox.ReadThreadAsync(test.OwnerId, alias, "solo", 20, default))!.Select(m => m.Subject));
        Assert.Null(await test.Inbox.ReadThreadAsync(test.OwnerId, bobAlias, "b1", 20, default));

        var counts = (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.ToDictionary(m => m.MessageId, m => m.ThreadCount);
        Assert.Equal((3, 1, 1), (counts["t2"], counts["solo"], counts["other"]));

        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Queue.EnqueueAsync(test.OwnerId,
            new TabWorkRequest("thread", "mail", "Summarize thread", Kind: JobKind.SummarizeMessages, ConnectionAlias: alias,
                Thread: true), replaySafe: true, default));
    }

    [PostgresFact]
    public async Task ThreadSourceReadsRecentSyncedThreadsOwnerScopedWithTheirConnectionState()
    {
        await using var test = await CreateAsync(postgres);
        var outlook = await test.ConnectAsync(test.OwnerId, "graph", "alice-outlook");
        var gmail = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        var bobAlias = await test.ConnectAsync(test.OtherOwnerId, "graph", "bob-outlook");
        var now = DateTimeOffset.UtcNow;
        InboxMessage At(string id, string subject, double hoursAgo, string? thread) =>
            Message(id, subject) with { ReceivedAt = now.AddHours(-hoursAgo), ConversationId = thread };
        await test.SeedAsync(test.OwnerId, outlook, At("old", "Plan", 10 * 24, "conv"), At("new", "Re: Plan", 1, "conv"),
            At("stale", "Stale", 9 * 24, "stale-conv"), At("solo", "Solo", 2, null));
        await test.SeedAsync(test.OwnerId, gmail, At("g1", "Gmail", 3, "conv"));
        await test.SeedAsync(test.OtherOwnerId, bobAlias, At("b1", "Bob's", 1, "conv"));
        await test.ClassifyAsync(test.OwnerId, gmail, ("g1", MailCategory.Reply, MailSuggestion.Keep));
        Assert.True(await test.WithLeaseAsync(test.OwnerId, gmail, (fence, _) =>
            test.Inbox.RecordFailureAsync(test.OwnerId, gmail, InboxSyncStatus.Reconnect, "Reconnect.", fence, default)));

        var source = new InboxMessageThreadSource(test.Inbox, TimeProvider.System);
        var list = await source.ListRecentThreadsAsync(test.OwnerId, new MessageThreadQuery(), default);

        Assert.Equal([("Gmail", true, MessageConnectionState.NeedsReconnect, 1), ("Re: Plan", false, MessageConnectionState.Connected, 2),
                ("Solo", false, MessageConnectionState.Connected, 1)],
            list.Threads.Select(t => (t.Subject, t.NeedsYou, t.Connection.State, t.Messages.Count)));
        Assert.Equal(new[] { gmail, outlook }.Order(), list.Connections.Select(c => c.Alias).Order());
        Assert.Equal(["Plan", "Re: Plan"], (await source.ReadThreadAsync(test.OwnerId, list.Threads[1].Key, default))!.Messages
            .Select(m => m.Text.Replace("Preview of ", "", StringComparison.Ordinal)));

        var bob = Assert.Single((await source.ListRecentThreadsAsync(test.OtherOwnerId, new MessageThreadQuery(), default)).Threads);
        Assert.Null(await source.ReadThreadAsync(test.OwnerId, bob.Key, default));
        Assert.Null(await source.ReadThreadAsync(test.OtherOwnerId, list.Threads[1].Key, default));
    }

    [PostgresFact]
    public async Task MessageThreadListKeepsAMailboxWithoutAGrantAndItsLastSync()
    {
        await using var test = await CreateAsync(postgres);
        var kept = await test.ConnectAsync(test.OwnerId, "graph", "alice-outlook");
        var orphan = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        var bobAlias = await test.ConnectAsync(test.OtherOwnerId, "graph", "bob-outlook");
        await test.SeedAsync(test.OwnerId, orphan, Message("a", "First"));
        var synced = (await test.ReadStateAsync(test.OwnerId, orphan)).LastSuccessAtUtc;
        await using (var db = test.Factory.CreateDbContext())
        {
            await db.ConnectedAccounts.IgnoreQueryFilters().Where(a => a.ConnectionId == orphan).ExecuteDeleteAsync();
        }

        var source = new InboxMessageThreadSource(test.Inbox, new FakeTimeProvider(Received.AddDays(1)));
        var connections = (await source.ListRecentThreadsAsync(test.OwnerId, new MessageThreadQuery(), default)).Connections;

        Assert.Equal(new[] { kept, orphan }.Order(), connections.Select(connection => connection.Alias).Order());
        var saved = Assert.Single(connections, connection => connection.Alias == orphan);
        Assert.Equal(("alice-gmail@example.test", MessageSourceKind.Gmail, MessageConnectionState.Disconnected),
            (saved.DisplayName, saved.Source, saved.State));
        Assert.NotNull(synced);
        Assert.Equal(synced, saved.LastSyncedAtUtc);
        Assert.DoesNotContain(connections, connection => connection.Alias == bobAlias);
        Assert.Equal(kept, Assert.Single((await test.Inbox.GetTodayAsync(test.OwnerId, default)).Mailboxes).Alias);
    }

    [PostgresFact]
    public async Task InboxWritesRequireTheOwnersCurrentGrantAndAHeldLease()
    {
        await using var test = await CreateAsync(postgres);
        var alias = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        var bobAlias = await test.ConnectAsync(test.OtherOwnerId, "google", "bob-gmail");
        var batch = new InboxSyncBatch([Message("a", "First")], [], true, "cursor", false);

        var (job, lease) = await test.ClaimAsync(test.OwnerId, alias);
        var fence = await test.FenceAsync(test.OwnerId, alias, lease);
        var stale = fence with { GrantRevision = Guid.NewGuid() };
        var lost = fence with { Lease = lease with { Token = Guid.NewGuid() } };
        Assert.Equal(InboxWriteResult.ConnectionChanged, (await test.Inbox.ApplyAsync(test.OwnerId, alias, batch, stale, default)).Result);
        Assert.Equal(InboxWriteResult.LeaseLost, (await test.Inbox.ApplyAsync(test.OwnerId, alias, batch, lost, default)).Result);
        Assert.False(await test.Inbox.RecordFailureAsync(test.OwnerId, alias, InboxSyncStatus.Reconnect, "x", stale, default));
        Assert.False(await test.Inbox.RecordFailureAsync(test.OwnerId, alias, InboxSyncStatus.Failed, "x", lost, default));
        Assert.False(await test.Inbox.RecordFailureAsync(test.OwnerId, alias, InboxSyncStatus.Cancelled, "x", fence,
            default, onlyIfCancelRequested: true));

        // The owner's own lease and Bob's exact grant revision still can't reach Bob's connection.
        var bobRevision = (await test.Accounts(test.OtherOwnerId).GetGrantAsync(bobAlias, default))!.Revision;
        Assert.Equal(InboxWriteResult.ConnectionChanged,
            (await test.Inbox.ApplyAsync(test.OwnerId, bobAlias, batch, fence with { GrantRevision = bobRevision }, default)).Result);

        Assert.True(await test.Queue.CancelAsync(test.OwnerId, job.Id, default));
        Assert.Equal(InboxWriteResult.CancelRequested, (await test.Inbox.ApplyAsync(test.OwnerId, alias, batch, fence, default)).Result);
        Assert.Empty((await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages);
        await using (var db = test.Factory.CreateDbContext())
        {
            Assert.False(await db.InboxSyncStates.IgnoreQueryFilters().AnyAsync());
        }
        Assert.True(await test.Inbox.RecordFailureAsync(test.OwnerId, alias, InboxSyncStatus.Cancelled, "Cancelled.", fence,
            default, onlyIfCancelRequested: true));
        Assert.Equal(InboxSyncStatus.Cancelled, (await test.ReadStateAsync(test.OwnerId, alias)).Status);

        await using (var db = test.Factory.CreateDbContext())
        {
            await db.Database.ExecuteSqlAsync($"""UPDATE jobs SET "LeaseUntil" = clock_timestamp() - interval '1 second' WHERE "Id" = {job.Id}""");
        }
        Assert.Equal(InboxWriteResult.LeaseLost, (await test.Inbox.ApplyAsync(test.OwnerId, alias, batch, fence, default)).Result);
        Assert.False(await test.Inbox.RecordFailureAsync(test.OwnerId, alias, InboxSyncStatus.Cancelled, "x", fence, default));
    }

    [PostgresFact]
    public async Task AReconnectSupersedesAnInFlightSyncAndNeverLosesACacheGeneration()
    {
        await using var test = await CreateAsync(postgres);
        var alias = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "First"));

        var (job, lease) = await test.ClaimAsync(test.OwnerId, alias);
        var oldFence = await test.FenceAsync(test.OwnerId, alias, lease);
        await test.ReconnectAsync(test.OwnerId, alias, "google", "alice-gmail");

        // Changes and failures read with the old grant are discarded.
        var batch = new InboxSyncBatch([Message("a", "First"), Message("b", "Second")], [], true, "old-grant", false);
        Assert.Equal(InboxWriteResult.ConnectionChanged, (await test.Inbox.ApplyAsync(test.OwnerId, alias, batch, oldFence, default)).Result);
        Assert.False(await test.Inbox.RecordFailureAsync(test.OwnerId, alias, InboxSyncStatus.Reconnect, "x", oldFence, default));
        Assert.Equal(InboxSyncStatus.Succeeded, (await test.ReadStateAsync(test.OwnerId, alias)).Status);
        Assert.Equal(["a"], (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.Select(m => m.MessageId));

        var current = await test.FenceAsync(test.OwnerId, alias, lease);
        Assert.Equal(InboxWriteResult.Saved, (await test.Inbox.ApplyAsync(test.OwnerId, alias, batch, current, default)).Result);
        await test.Queue.FinishAsync(job, WorkItemStatus.Completed, "Done.", null, null, TimeSpan.Zero, default);

        // A reconnect racing revocations never loses an increment, so no earlier generation is reused.
        var before = (await test.Accounts(test.OwnerId).GetCacheScopeAsync(alias, default))!.Value.Generation;
        Assert.Equal(1, before);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => test.Accounts(test.OwnerId).BumpCacheGenerationAsync(alias, default))
            .Append(test.ReconnectAsync(test.OwnerId, alias, "google", "alice-gmail")));
        Assert.Equal(before + 21, (await test.Accounts(test.OwnerId).GetCacheScopeAsync(alias, default))!.Value.Generation);
    }

    [PostgresFact]
    public async Task RecordedFailuresKeepTheLastGoodSnapshotAndDisconnectingOutlivesTheConnection()
    {
        await using var test = await CreateAsync(postgres);
        var alias = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "First"));
        var good = await test.ReadStateAsync(test.OwnerId, alias);

        Assert.True(await test.WithLeaseAsync(test.OwnerId, alias, (fence, _) =>
            test.Inbox.RecordFailureAsync(test.OwnerId, alias, InboxSyncStatus.Failed, new string('x', 300), fence, default)));

        var failed = await test.ReadStateAsync(test.OwnerId, alias);
        Assert.Equal((InboxSyncStatus.Failed, good.Cursor, good.LastSuccessAtUtc), (failed.Status, failed.Cursor, failed.LastSuccessAtUtc));
        Assert.Equal(256, failed.LastError!.Length);
        Assert.True(failed.LastAttemptAtUtc >= good.LastAttemptAtUtc);
        Assert.Equal("cursor", await test.Inbox.GetCursorAsync(test.OwnerId, alias, default));
        Assert.Equal(["a"], (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.Select(m => m.MessageId));

        await test.Accounts(test.OwnerId).BumpCacheGenerationAsync(alias, default);
        Assert.Equal(1, (await test.Accounts(test.OwnerId).GetCacheScopeAsync(alias, default))!.Value.Generation);
        Assert.Null(await test.Accounts(test.OtherOwnerId).GetCacheScopeAsync(alias, default));

        // Disconnecting bumps the generation too, and the bump outlives the deleted connection and its Inbox.
        Assert.Equal("google", await test.Accounts(test.OwnerId).RemoveAsync(alias, default));
        Assert.Null(await test.Accounts(test.OwnerId).GetCacheScopeAsync(alias, default));
        Assert.Null(await test.Inbox.GetCursorAsync(test.OwnerId, alias, default));
        Assert.Empty((await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages);
        await using var db = await test.Scoped.CreateDbContextAsync(test.OwnerId);
        Assert.Equal(2, (await db.ConnectionCacheGenerations.SingleAsync(g => g.ConnectionId == alias)).Generation);
    }

    [PostgresFact]
    public async Task AnUnsavableBatchRollsBackAndKeepsTheLastGoodSnapshot()
    {
        await using var test = await CreateAsync(postgres);
        var alias = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "First"));
        var good = await test.ReadStateAsync(test.OwnerId, alias);

        var error = await Record.ExceptionAsync(() => test.ApplyAsync(test.OwnerId, alias, new([Message("b", "Second"),
            Message("c", "Third") with { Sender = new string('x', 300) }], [], true, "cursor-2", false)));

        Assert.True(PersistenceAccessException.IsNonTransientWriteFailure(error!));
        Assert.Equal(["a"], (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.Select(m => m.MessageId));
        var state = await test.ReadStateAsync(test.OwnerId, alias);
        Assert.Equal((InboxSyncStatus.Succeeded, good.Cursor, good.LastSuccessAtUtc), (state.Status, state.Cursor, state.LastSuccessAtUtc));
    }

    [PostgresFact]
    public async Task ClassificationWriteFailureRollsBackTheWholeBatch()
    {
        await using var test = await CreateAsync(postgres);
        var alias = await test.ConnectAsync(test.OwnerId, "graph", "alice-outlook");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "First"), Message("b", "Second"));
        var messages = await test.Inbox.ReadMessagesAsync(test.OwnerId, alias, 2, default);
        Assert.Equal(2, messages.Count);
        var writes = 0;
        test.Faults.Arm(sql => sql.Contains("UPDATE inbox_messages", StringComparison.Ordinal) && ++writes == 2);

        var error = await Record.ExceptionAsync(() => test.Inbox.SaveAsync(test.OwnerId, alias, messages
            .Select(m => new MailClassification(m.Id, m.Subject, MailCategory.Reply, "Synthetic reason.")).ToArray(), default));

        Assert.NotNull(error);
        Assert.All((await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages, message => Assert.Null(message.Attention));
    }

    [PostgresFact]
    public async Task ClassificationsAreSavedProtectedAndOnlyForTheContentThatWasRead()
    {
        await using var test = await CreateAsync(postgres);
        var alias = await test.ConnectAsync(test.OwnerId, "graph", "alice-outlook");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "Old note"), Message("b", "Contract to sign"), Message("c", "Sale today only"));
        Assert.True(await test.Inbox.SetHandledAsync(test.OwnerId, alias, "a", true, default));

        // Newest unhandled first; handled messages are never read for classification.
        var read = await test.Inbox.ReadMessagesAsync(test.OwnerId, alias, 10, default);
        Assert.Equal(["Sale today only", "Contract to sign"], read.Select(m => m.Subject));
        Assert.Equal("Preview of Contract to sign", read[1].Body);
        // PostgreSQL rejects half a surrogate pair, so rationales are cut and repaired by code point.
        await test.Inbox.SaveAsync(test.OwnerId, alias, [
            new(read[0].Id, read[0].Subject, MailCategory.None, new string('a', 299) + "\U0001F600", MailSuggestion.Delete),
            new(read[1].Id, read[1].Subject, MailCategory.TakeAction, "Check this\uD83D", MailSuggestion.Keep)], default);
        // Another mailbox's scope can't save these IDs.
        await test.Inbox.SaveAsync(test.OwnerId, "other-alias",
            [new(read[1].Id, read[1].Subject, MailCategory.Reply, "Wrong mailbox.")], default);

        var messages = (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.ToDictionary(m => m.MessageId);
        Assert.Equal((InboxGroup.NeedsYou, "Take action", "Check this\uFFFD"), (messages["b"].Group, messages["b"].StatusLabel, messages["b"].Rationale));
        Assert.Equal((InboxGroup.SuggestedCleanup, MailSuggestion.Delete, new string('a', 299)),
            (messages["c"].Group, messages["c"].Suggestion, messages["c"].Rationale));
        Assert.Null(messages["a"].Attention);
        await using (var db = await test.Scoped.CreateDbContextAsync(test.OwnerId))
        {
            var stored = await db.InboxMessages.SingleAsync(m => m.ProviderMessageId == "b");
            Assert.DoesNotContain("Contract to sign", stored.Preview);
            Assert.DoesNotContain("Check this", stored.ClassificationRationale);
            Assert.DoesNotContain("cursor", (await db.InboxSyncStates.SingleAsync()).Cursor);
        }

        // A result for content that changed after it was read is not saved.
        var stale = (await test.Inbox.ReadMessagesAsync(test.OwnerId, alias, 10, default)).Single(m => m.Id.EndsWith(":b", StringComparison.Ordinal));
        await test.ApplyAsync(test.OwnerId, alias, new([Message("b", "Contract withdrawn")], [], false, "cursor-2", false));
        await test.Inbox.SaveAsync(test.OwnerId, alias, [new(stale.Id, stale.Subject, MailCategory.Reply, "Stale.")], default);
        Assert.Null((await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.Single(m => m.MessageId == "b").Attention);
        // Unclassified content is read first again.
        Assert.Equal("Contract withdrawn", (await test.Inbox.ReadMessagesAsync(test.OwnerId, alias, 10, default))[0].Subject);
    }

    [PostgresFact]
    public async Task UnreadableSavedPayloadsDegradePerMessageAndAFullRefreshReplacesThem()
    {
        await using var test = await CreateAsync(postgres);
        var alias = await test.ConnectAsync(test.OwnerId, "graph", "alice-outlook");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "First"), Message("b", "Second"));
        await test.ClassifyAsync(test.OwnerId, alias, ("a", MailCategory.Reply, MailSuggestion.Keep), ("b", MailCategory.Reply, MailSuggestion.Keep));
        await using var db = test.Factory.CreateDbContext();
        // Simulates values the current key ring can no longer decrypt.
        await db.Database.ExecuteSqlAsync($"""UPDATE inbox_messages SET "ClassificationRationale" = 'not-ciphertext' WHERE "ProviderMessageId" = 'a'""");

        var messages = (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.ToDictionary(m => m.MessageId);
        Assert.Equal((MailCategory.Reply, InboxStore.UnreadableRationale), (messages["a"].Attention, messages["a"].Rationale));
        Assert.Equal("Reason.", messages["b"].Rationale);

        await db.Database.ExecuteSqlAsync($"""UPDATE inbox_messages SET "Preview" = 'not-ciphertext' WHERE "ProviderMessageId" = 'b'""");
        await db.Database.ExecuteSqlAsync($"""UPDATE inbox_sync_states SET "Cursor" = 'not-ciphertext'""");
        Assert.Null(await test.Inbox.GetCursorAsync(test.OwnerId, alias, default));
        Assert.Equal("", (await test.Inbox.ReadMessagesAsync(test.OwnerId, alias, 10, default)).Single(m => m.Id.EndsWith(":b", StringComparison.Ordinal)).Body);

        await test.SeedAsync(test.OwnerId, alias, Message("a", "First"), Message("b", "Second"));

        Assert.Equal("cursor", await test.Inbox.GetCursorAsync(test.OwnerId, alias, default));
        var bodies = (await test.Inbox.ReadMessagesAsync(test.OwnerId, alias, 10, default)).ToDictionary(m => m.Id.Split(':', 3)[2], m => m.Body);
        Assert.Equal("Preview of Second", bodies["b"]);
        messages = (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.ToDictionary(m => m.MessageId);
        // The unreadable preview couldn't prove "b" was unchanged, so it awaits a new classification; "a" keeps its own.
        Assert.Null(messages["b"].Attention);
        Assert.Equal(MailCategory.Reply, messages["a"].Attention);
    }

    [PostgresFact]
    public async Task OnlyConnectionsWithoutARecentAttemptOrPendingSyncAreDue()
    {
        await using var test = await CreateAsync(postgres);
        var aliceAlias = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        var bobAlias = await test.ConnectAsync(test.OtherOwnerId, "graph", "bob-outlook");
        var now = DateTimeOffset.UtcNow;

        Assert.Equal(new[] { (test.OwnerId, aliceAlias), (test.OtherOwnerId, bobAlias) }.OrderBy(d => d.Item2),
            (await test.SystemJobs.ListDueAsync(now.AddMinutes(-15), default)).OrderBy(d => d.Alias));

        await test.SeedAsync(test.OtherOwnerId, bobAlias, Message("a", "Synced"));
        var pending = await test.Queue.EnqueueAsync(test.OwnerId, new TabWorkRequest("pending", "mail", "Sync", Kind: JobKind.SyncInbox,
            ConnectionAlias: aliceAlias), replaySafe: true, default);
        Assert.Empty(await test.SystemJobs.ListDueAsync(now.AddMinutes(-15), default));
        Assert.Equal([(test.OtherOwnerId, bobAlias)], await test.SystemJobs.ListDueAsync(DateTimeOffset.UtcNow.AddMinutes(1), default));

        // A connection that needs reconnecting is never scheduled. The pending job is claimed first (FIFO).
        var claimed = Assert.IsType<JobSnapshot>(await test.SystemJobs.ClaimAsync(default));
        Assert.Equal(pending.Id, claimed.Id);
        var aliceLease = new JobLease(test.OwnerId, claimed.Id, claimed.LeaseToken);
        Assert.True(await test.Inbox.RecordFailureAsync(test.OwnerId, aliceAlias, InboxSyncStatus.Reconnect, "Reconnect.",
            await test.FenceAsync(test.OwnerId, aliceAlias, aliceLease), default));
        await test.Queue.FinishAsync(claimed, WorkItemStatus.Completed, "Done.", null, null, TimeSpan.Zero, default);
        Assert.True(await test.WithLeaseAsync(test.OtherOwnerId, bobAlias, (fence, _) =>
            test.Inbox.RecordFailureAsync(test.OtherOwnerId, bobAlias, InboxSyncStatus.Reconnect, "Reconnect.", fence, default)));
        Assert.Empty(await test.SystemJobs.ListDueAsync(DateTimeOffset.UtcNow.AddMinutes(1), default));
    }

    private static (InboxWriteResult, int, int, int) Counts(InboxApplyResult result) => (result.Result, result.Added, result.Updated, result.Removed);
}
