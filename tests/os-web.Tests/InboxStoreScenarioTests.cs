using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;
using static TayOs.Tests.Infrastructure.InboxDatabaseTest;

namespace TayOs.Tests;

/// <summary>
/// The owner's saved Inbox through <c>AddMail()</c>: owner isolation, Today and dismissals, overview paging, how synced
/// changes keep Taylor OS state, threads, classifications, protected storage and the account sync schedule.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class InboxStoreScenarioTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset Received = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    [PostgresFact]
    public async Task OwnersNeverSeeEachOthersMessagesCursorsOrClassifications()
    {
        // Arrange
        await using var test = await CreateAsync(postgres);
        var (aliceAlias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "same-provider-subject");
        var (bobAlias, _) = await test.ConnectAsync(test.OtherOwnerId, ConnectedAccountProviders.Google, "same-provider-subject");
        await test.SeedAsync(test.OwnerId, aliceAlias, Message("shared-id", "Alice's message"));
        await test.SeedAsync(test.OtherOwnerId, bobAlias, Message("shared-id", "Bob's message"), Message("bob-only", "Bob only"));
        var aliceContent = test.Alice.Mail.Content;
        var bobMessages = await test.Bob.Mail.Content.ReadMessagesAsync(bobAlias, 10, default);

        // Act
        var handledBobs = await test.Inbox.SetHandledAsync(bobAlias, "bob-only", true, default);
        // Alice's scope can't save classifications for Bob's messages, even with their exact IDs.
        await test.Alice.Mail.Classifications.SaveAsync(null,
            bobMessages.Select(m => new MailClassification(m.Id, m.Subject, MailCategory.Reply, "x", MailSuggestion.Delete)).ToList(), default);
        // A sync queued by one owner can't target another owner's connection, so Bob's cursor is never read for Alice.
        var sync = await Record.ExceptionAsync(() => test.Orchestrator.QueueAsync(new TabWorkRequest("steal", "mail", "Sync",
            Kind: MailJobKinds.SyncInbox, ConnectionAlias: bobAlias)));
        var summary = await Record.ExceptionAsync(() => test.Orchestrator.QueueAsync(new TabWorkRequest("thread", "mail",
            "Summarize thread", Kind: MailJobKinds.SummarizeMessages, ConnectionAlias: bobAlias, Thread: true)));

        // Assert
        Assert.False(handledBobs);
        Assert.IsType<InvalidOperationException>(sync);
        Assert.IsType<InvalidOperationException>(summary);
        var alice = await test.Inbox.GetOverviewAsync(new InboxQuery(), default);
        Assert.Equal(aliceAlias, Assert.Single(alice.Mailboxes).Alias);
        Assert.Equal("Alice's message", Assert.Single(alice.Messages).Subject);
        Assert.Empty(await aliceContent.ReadMessagesAsync(bobAlias, 10, default));
        Assert.Null(await aliceContent.ReadMessageAsync(bobAlias, "bob-only", default));
        Assert.Null(await test.Inbox.GetMessageAsync(bobAlias, "shared-id", default));
        Assert.Equal("Alice's message", (await test.Inbox.GetMessageAsync(aliceAlias, "shared-id", default))?.Subject);
        Assert.Equal("Bob's message", (await test.Bob.Mail.Inbox.GetMessageAsync(bobAlias, "shared-id", default))?.Subject);
        Assert.Null(await aliceContent.ReadThreadAsync(bobAlias, "bob-only", 10, default));
        Assert.Equal(["Alice's message"], (await aliceContent.ReadMessagesAsync(null, 10, default)).Select(m => m.Subject));
        Assert.All((await test.Bob.Mail.Inbox.GetOverviewAsync(new InboxQuery(), default)).Messages, m =>
        {
            Assert.Null(m.Attention);
            Assert.Null(m.HandledAtUtc);
        });
    }

    [PostgresFact]
    public async Task NarrowingToCalendarOnlyHidesCachedMailAndRejectsMessageJobs()
    {
        // Arrange
        await using var test = await CreateAsync(postgres);
        var (mailbox, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "mail");
        var (calendarOnly, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "narrow");
        var receivedAt = test.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(-1);
        await test.SeedAsync(test.OwnerId, mailbox, Message("a", "Keep visible") with { ReceivedAt = receivedAt });
        await test.SeedAsync(test.OwnerId, calendarOnly, Message("b", "Hide after narrowing") with { ReceivedAt = receivedAt });
        var threadSource = test.Alice.Mail.Threads;
        var store = test.Alice.AccountConnections();
        var target = Assert.IsType<ReconnectTarget>(await store.GetReconnectTargetAsync(ConnectedAccountProviders.Google, calendarOnly, default));

        // Act
        var visibleBefore = (await test.Inbox.GetOverviewAsync(new InboxQuery(), default)).Messages.Count;
        var messageBefore = await test.Inbox.GetMessageAsync(calendarOnly, "b", default);
        var hiddenThread = Assert.Single((await threadSource.ListRecentThreadsAsync(new(), default)).Threads,
            thread => thread.Connection.Alias == calendarOnly);
        var status = await store.SaveAsync(ConnectedAccountProviders.Google, target,
            new ProviderAccount("narrow", "Calendar only"),
            new DelegatedTokens("synthetic-access", "synthetic-refresh", DateTimeOffset.UtcNow.AddHours(1), GoogleClientId), default,
            access: CalendarAccountAccess.Read);
        var summary = await Record.ExceptionAsync(() => test.Orchestrator.QueueAsync(new TabWorkRequest("narrow", "mail",
            "Summarize message", Kind: MailJobKinds.SummarizeMessages, ConnectionAlias: calendarOnly, MessageId: "b")));

        // Assert
        Assert.Equal(2, visibleBefore);
        Assert.NotNull(messageBefore);
        Assert.Equal("reconnected", status);
        Assert.IsType<InvalidOperationException>(summary);
        var today = await test.Inbox.GetTodayAsync(default);
        Assert.Equal(mailbox, Assert.Single(today.Mailboxes, account => account.CanReadMail).Alias);
        Assert.Equal("Calendar only", Assert.Single(today.Mailboxes, account => !account.CanReadMail).DisplayName);
        Assert.Equal("Keep visible", Assert.Single((await test.Inbox.GetOverviewAsync(new InboxQuery(), default)).Messages).Subject);
        var content = test.Alice.Mail.Content;
        Assert.Empty(await content.ReadMessagesAsync(calendarOnly, 10, default));
        Assert.Null(await content.ReadMessageAsync(calendarOnly, "b", default));
        Assert.Null(await test.Inbox.GetMessageAsync(calendarOnly, "b", default));
        var threads = await threadSource.ListRecentThreadsAsync(new(), default);
        Assert.Equal(mailbox, Assert.Single(threads.Connections).Alias);
        Assert.Equal(mailbox, Assert.Single(threads.Threads).Connection.Alias);
        Assert.Null(await threadSource.ReadThreadAsync(hiddenThread.Key, default));
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DismissalAndUndoAreScopedToTheOwnersCurrentSavedMessage(bool notForMe)
    {
        // Arrange
        var disposition = notForMe ? InboxDisposition.NotForMe : InboxDisposition.Handled;
        await using var test = await CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice-gmail");
        var (otherAlias, _) = await test.ConnectAsync(test.OtherOwnerId, ConnectedAccountProviders.Google, "bob-gmail");
        var bobInbox = test.Bob.Mail.Inbox;
        var message = Message("same", "Please verify");
        await test.SeedAsync(test.OwnerId, alias, message);
        await test.SeedAsync(test.OtherOwnerId, otherAlias, message);
        await test.ClassifyAsync(test.OwnerId, alias, ("same", MailCategory.Verify, MailSuggestion.Archive));
        await test.ClassifyAsync(test.OtherOwnerId, otherAlias, ("same", MailCategory.Verify, MailSuggestion.Keep));
        var saved = Assert.Single((await test.Inbox.GetTodayAsync(default)).NeedsYou.Messages);

        // Act
        var bobDismiss = await bobInbox.DismissAsync(alias, "same", saved.ContentVersion, disposition, default);
        var undo = Assert.IsType<InboxAttentionUndo>(await test.Inbox.DismissAsync(alias, "same", saved.ContentVersion, disposition, default));
        var dismissed = await test.Inbox.GetOverviewAsync(new InboxQuery(), default);
        // A link reads the message in its current folder, whatever the overview's filters and paging.
        var linked = await test.Inbox.GetMessageAsync(alias, "same", default);
        int? needsYouAfterReclassify = null;
        if (notForMe)
        {
            // A later classification doesn't bring back mail the owner marked as not for them.
            await test.ClassifyAsync(test.OwnerId, alias, ("same", MailCategory.Reply, MailSuggestion.Delete));
            needsYouAfterReclassify = (await test.Inbox.GetTodayAsync(default)).NeedsYou.Total;
        }
        var bobUndo = await bobInbox.UndoDismissalAsync(undo, default);
        var undone = await test.Inbox.UndoDismissalAsync(undo, default);
        var restored = Assert.Single((await test.Inbox.GetTodayAsync(default)).NeedsYou.Messages).Attention;
        // Once the message changes, neither an undo nor a dismissal of the old content applies.
        var stale = Assert.IsType<InboxAttentionUndo>(await test.Inbox.DismissAsync(alias, "same", saved.ContentVersion, disposition, default));
        await test.SeedAsync(test.OwnerId, alias, message with { Preview = "A new request." });
        var staleUndo = await test.Inbox.UndoDismissalAsync(stale, default);
        var staleDismiss = await test.Inbox.DismissAsync(alias, "same", saved.ContentVersion, disposition, default);

        // Assert
        Assert.Null(bobDismiss);
        Assert.Equal(0, dismissed.NeedsYouTotal);
        Assert.Empty(dismissed.Group(InboxGroup.SuggestedCleanup).Messages);
        // Dismissing is Taylor OS state only; the message stays unread.
        Assert.False(Assert.Single(dismissed.Group(InboxGroup.LeftAlone).Messages).IsRead);
        Assert.Equal(InboxGroup.LeftAlone, linked?.Group);
        Assert.False(linked!.IsRead);
        Assert.Equal(notForMe ? 0 : null, needsYouAfterReclassify);
        Assert.False(bobUndo);
        Assert.True(undone);
        Assert.Equal(MailCategory.Verify, restored);
        Assert.Single((await bobInbox.GetTodayAsync(default)).NeedsYou.Messages);
        Assert.False(staleUndo);
        Assert.Null(staleDismiss);
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [PostgresTheory]
    [InlineData("left alone, two at a time", "pct,n3", 5, true)]
    [InlineData("needs you, beside a left-alone page", "old", 1, false)]
    [InlineData("whole Inbox", "pct,n3,n2,n1,old,o1", 6, false)]
    [InlineData("whole Inbox, two at a time", "pct,n3", 6, false)]
    [InlineData("one mailbox", "o1", 1, false)]
    [InlineData("left alone, four at a time", "pct,n3,n2,n1", 5, true)]
    [InlineData("left alone, oldest first", "o1", 5, true)]
    [InlineData("search with literal % and _", "pct", 1, false)]
    [InlineData("search that only matches with wildcards", "", 0, false)]
    [InlineData("unread only", "old,pct,n2,n1,o1", 5, false)]
    public async Task OverviewFiltersAndSortsBeforeLimitingAndPagesThroughOlderMessages(string view, string expected, int total,
        bool more)
    {
        // Arrange
        await using var test = await CreateAsync(postgres);
        var (gmail, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice-gmail");
        var (outlook, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Graph, "alice-outlook");
        static InboxMessage At(string id, string subject, int minutes, bool isRead = false) =>
            Message(id, subject, isRead) with { ReceivedAt = Received.AddMinutes(minutes) };
        await test.SeedAsync(test.OwnerId, gmail, At("old", "Old invoice", 1), At("n1", "Newer 1", 10), At("n2", "Newer 2", 11),
            At("n3", "Newer 3", 12, isRead: true), At("pct", "100% off_today", 13));
        await test.SeedAsync(test.OwnerId, outlook, At("o1", "Outlook note", 0));
        await test.ClassifyAsync(test.OwnerId, gmail, ("old", MailCategory.Reply, MailSuggestion.Keep));
        var query = view switch
        {
            "left alone, two at a time" or "needs you, beside a left-alone page" => new InboxQuery(Limits: Limit(InboxGroup.LeftAlone, 2)),
            "whole Inbox" => new InboxQuery(),
            "whole Inbox, two at a time" => new InboxQuery { InboxLimit = 2 },
            "one mailbox" => new InboxQuery(Mailbox: outlook, Limits: Limit(InboxGroup.LeftAlone, 1)),
            "left alone, four at a time" => new InboxQuery(Limits: Limit(InboxGroup.LeftAlone, 4)),
            "left alone, oldest first" => new InboxQuery(Sort: InboxSort.Oldest, Limits: Limit(InboxGroup.LeftAlone, 1)),
            "search with literal % and _" => new InboxQuery(Search: "0% OFF_"),
            "search that only matches with wildcards" => new InboxQuery(Search: "1_0"),
            _ => new InboxQuery(UnreadOnly: true)
        };

        // Act
        var page = await test.Inbox.GetOverviewAsync(query, default);

        // Assert
        // The oldest message still reaches Needs you, and the other mailbox isn't crowded out by newer mail.
        var (messages, count, hasMore) = view switch
        {
            "needs you, beside a left-alone page" => (page.Group(InboxGroup.NeedsYou).Messages, page.NeedsYouTotal, false),
            "whole Inbox" or "whole Inbox, two at a time" => (page.Inbox.Messages, page.Inbox.Total, false),
            "one mailbox" or "unread only" or "search with literal % and _" or "search that only matches with wildcards" =>
                (page.Messages, page.Messages.Count, false),
            _ => (page.Group(InboxGroup.LeftAlone).Messages, page.Group(InboxGroup.LeftAlone).Total,
                page.Group(InboxGroup.LeftAlone).HasMore)
        };
        Assert.Equal(expected, string.Join(',', messages.Select(m => m.MessageId)));
        Assert.Equal(total, count);
        Assert.Equal(more, hasMore);
    }

    [PostgresFact]
    public async Task SyncedChangesKeepTaylorOsStateUntilTheContentChanges()
    {
        // Arrange
        await using var test = await CreateAsync(postgres);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice-gmail");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "Invoice"), Message("b", "Lunch?"), Message("c", "Newsletter"),
            Message("s", "Sender changes"), Message("p", "Preview removed"), Message("k", "Unchanged"));
        var handled = await test.Inbox.SetHandledAsync(alias, "a", true, default);
        await test.ClassifyAsync(test.OwnerId, alias, ("b", MailCategory.Reply, MailSuggestion.Keep), ("c", MailCategory.None, MailSuggestion.Archive),
            ("s", MailCategory.Reply, MailSuggestion.Keep), ("p", MailCategory.Reply, MailSuggestion.Keep), ("k", MailCategory.Verify, MailSuggestion.Keep));
        var before = (await test.Inbox.GetOverviewAsync(new InboxQuery(), default)).Messages.ToDictionary(m => m.MessageId);
        test.Provider.Deliver(mailbox, Message("d", "New request"), Message("b", "Lunch moved"),
            Message("s", "Sender changes") with { Sender = "Someone else <else@example.test>" },
            Message("p", "Preview removed") with { Preview = null }, Message("k", "Unchanged"), Message("a", "Invoice"));
        test.Provider.RemoveFromInbox(mailbox, "c");

        // Act
        var delta = Assert.Single((await test.SyncAsync(test.OwnerId, alias)).Result.Summaries).Value;
        var messages = (await test.Inbox.GetOverviewAsync(new InboxQuery(), default)).Messages.ToDictionary(m => m.MessageId);
        // A full snapshot removes the messages it doesn't list.
        test.Provider.RemoveFromInbox(mailbox, "b");
        test.Provider.ExpireCursors(mailbox);
        var snapshot = Assert.Single((await test.SyncAsync(test.OwnerId, alias)).Result.Summaries).Value;

        // Assert
        Assert.True(handled);
        Assert.Equal("1 new, 3 updated, 1 removed", delta);
        Assert.Equal(["a", "b", "d", "k", "p", "s"], messages.Keys.Order(StringComparer.Ordinal));
        Assert.NotNull(messages["a"].HandledAtUtc);
        // Changed content is classified again; unchanged content keeps its classification and version.
        Assert.All(new[] { "b", "s", "p" }, id =>
        {
            Assert.Null(messages[id].Attention);
            Assert.True(messages[id].ContentVersion > before[id].ContentVersion);
        });
        Assert.Equal("Lunch moved", messages["b"].Subject);
        Assert.Equal((MailCategory.Verify, before["k"].ContentVersion), (messages["k"].Attention, messages["k"].ContentVersion));
        Assert.Equal("0 new, 0 updated, 1 removed after a full refresh", snapshot);
        Assert.Equal(["a", "d", "k", "p", "s"], (await test.Inbox.GetOverviewAsync(new InboxQuery(), default)).Messages
            .Select(m => m.MessageId).Order(StringComparer.Ordinal));
    }

    [PostgresFact]
    public async Task AThreadIsReadOwnerScopedNewestCappedAndOldestFirstAndAMovedMessageChangesBothConversations()
    {
        // Arrange
        await using var test = await CreateAsync(postgres);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Graph, "alice-outlook");
        var (bobAlias, _) = await test.ConnectAsync(test.OtherOwnerId, ConnectedAccountProviders.Graph, "bob-outlook");
        static InboxMessage At(string id, string subject, int minutes, string? thread) =>
            Message(id, subject) with { ReceivedAt = Received.AddMinutes(minutes), ConversationId = thread };
        await test.SeedAsync(test.OwnerId, alias, At("t1", "Plan", 1, "conv"), At("t2", "Re: Plan", 2, "conv"),
            At("t3", "Re: Plan", 3, "conv"), At("solo", "Solo", 4, null), At("other", "Other", 5, "other-conv"));
        await test.SeedAsync(test.OtherOwnerId, bobAlias, At("b1", "Bob's reply", 6, "conv"));
        var content = test.Alice.Mail.Content;

        // Act
        var thread = Assert.IsAssignableFrom<IReadOnlyList<MailContent>>(await content.ReadThreadAsync(alias, "t1", 2, default));
        var solo = await content.ReadThreadAsync(alias, "solo", 20, default);
        var bobs = await content.ReadThreadAsync(bobAlias, "b1", 20, default);
        var countsBefore = await ThreadCountsAsync(test, "t2", "solo", "other");
        // A message that moves to another conversation leaves its old one.
        test.Provider.Deliver(mailbox, At("t3", "Re: Plan", 3, "other-conv"));
        await test.SyncAsync(test.OwnerId, alias);

        // Assert
        Assert.Equal(["Re: Plan", "Re: Plan"], thread.Select(m => m.Subject));
        Assert.EndsWith(":t3", thread[1].Id, StringComparison.Ordinal);
        Assert.Equal(["Solo"], solo!.Select(m => m.Subject));
        Assert.Null(bobs);
        Assert.Equal((3, 1, 1), countsBefore);
        Assert.Equal((2, 2, 2), await ThreadCountsAsync(test, "t2", "t3", "other"));
        Assert.Equal(["Plan", "Re: Plan"], (await content.ReadThreadAsync(alias, "t1", 20, default))!.Select(m => m.Subject));
    }

    [PostgresFact]
    public async Task RecentThreadsAreOwnerScopedNeedsYouFirstWithTheirConnectionState()
    {
        // Arrange
        await using var test = await CreateAsync(postgres);
        var (outlook, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Graph, "alice-outlook");
        var (gmail, gmailMailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice-gmail");
        var (orphan, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice-old");
        var (bobAlias, _) = await test.ConnectAsync(test.OtherOwnerId, ConnectedAccountProviders.Graph, "bob-outlook");
        var now = DateTimeOffset.UtcNow;
        InboxMessage At(string id, string subject, double hoursAgo, string? thread, string? sender = null) =>
            Message(id, subject) with { ReceivedAt = now.AddHours(-hoursAgo), ConversationId = thread, Sender = sender ?? $"Sender {id} <{id}@example.test>" };
        await test.SeedAsync(test.OwnerId, outlook, At("old", "Plan", 10 * 24, "conv", "Ana Smith <ana@example.test>"),
            At("new", "Re: Plan", 1, "conv", "bob@corp.example"), At("stale", "Stale", 9 * 24, "stale-conv"), At("solo", "Solo", 2, null));
        await test.SeedAsync(test.OwnerId, gmail, At("g1", "Gmail", 3, "conv", "\"support@example.test\" <bounce@mailer.test>"));
        await test.SeedAsync(test.OwnerId, orphan, At("x1", "Saved before disconnecting", 4, "x"));
        await test.SeedAsync(test.OtherOwnerId, bobAlias, At("b1", "Bob's", 1, "conv"));
        await test.ClassifyAsync(test.OwnerId, gmail, ("g1", MailCategory.Reply, MailSuggestion.Keep));
        var lastSync = (await test.Inbox.GetOverviewAsync(new InboxQuery(), default)).Mailboxes.Single(m => m.Alias == orphan).LastSuccessAtUtc;
        test.Provider.SetFailure(gmailMailbox, AccountProviderFailure.ReconnectRequired);
        var reconnectRequired = await Record.ExceptionAsync(() => test.SyncAsync(test.OwnerId, gmail));
        await using (var db = test.Factory.CreateDbContext())
        {
            await db.Database.ExecuteSqlAsync($"""DELETE FROM google.accounts WHERE "OwnerId" = {test.OwnerId} AND "Alias" = {orphan}""");
        }
        var source = test.Alice.Mail.Threads;
        var bobSource = test.Bob.Mail.Threads;

        // Act
        var list = await source.ListRecentThreadsAsync(new MessageThreadQuery(), default);

        // Assert
        Assert.IsType<JobReconnectException>(reconnectRequired);
        Assert.Equal([("Gmail", true, MessageConnectionState.NeedsReconnect, 1), ("Re: Plan", false, MessageConnectionState.Connected, 2),
                ("Solo", false, MessageConnectionState.Connected, 1), ("Saved before disconnecting", false, MessageConnectionState.Disconnected, 1)],
            list.Threads.Select(t => (t.Subject, t.NeedsYou, t.Connection.State, t.Messages.Count)));
        Assert.Equal(new[] { gmail, orphan, outlook }.Order(), list.Connections.Select(c => c.Alias).Order());
        var saved = Assert.Single(list.Connections, c => c.Alias == orphan);
        Assert.Equal(("alice-old@example.test", new MessageSourceKind("Gmail"), lastSync), (saved.DisplayName, saved.Source, saved.LastSyncedAtUtc));
        // Participants are minimized to names or domains.
        var plan = list.Threads[1];
        Assert.Equal(["Ana Smith", "corp.example"], plan.Participants);
        Assert.Equal(["mailer.test"], list.Threads[0].Participants);
        Assert.DoesNotContain(list.Threads.SelectMany(t => t.Messages), m => m.Sender.Contains('@', StringComparison.Ordinal));
        Assert.All(list.Threads.Select(t => t.Key), key => Assert.DoesNotContain("conv", key, StringComparison.Ordinal));

        var reread = Assert.IsType<MessageThread>(await source.ReadThreadAsync(plan.Key, default));
        Assert.Equal(["Preview of Plan", "Preview of Re: Plan"], reread.Messages.Select(m => m.Text));
        Assert.Equal(MessageConnectionState.NeedsReconnect, (await source.ReadThreadAsync(list.Threads[0].Key, default))!.Connection.State);

        var bob = Assert.Single((await bobSource.ListRecentThreadsAsync(new MessageThreadQuery(), default)).Threads);
        Assert.NotEqual(plan.Key, bob.Key);
        Assert.Null(await source.ReadThreadAsync(bob.Key, default));
        Assert.Null(await bobSource.ReadThreadAsync(plan.Key, default));
        Assert.Null(await source.ReadThreadAsync("conv", default));
        Assert.Equal(outlook, Assert.Single((await test.Inbox.GetTodayAsync(default)).Mailboxes, m => m.Alias != gmail).Alias);
    }

    [PostgresFact]
    public async Task ALongThreadKeepsItsLatestMessagesOldestFirstWithBoundedText()
    {
        // Arrange
        await using var test = await CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Graph, "alice-outlook");
        var now = DateTimeOffset.UtcNow;
        await test.SeedAsync(test.OwnerId, alias, [.. Enumerable.Range(1, 25).Select(i => Message($"m{i:00}", new string('s', 300)) with
        {
            ReceivedAt = now.AddHours(i - 30), ConversationId = "conv", Preview = $"#{i:00} " + new string('b', 5000)
        })]);

        // Act
        var thread = Assert.Single((await test.Alice.Mail.Threads
            .ListRecentThreadsAsync(new MessageThreadQuery(), default)).Threads);

        // Assert
        Assert.Equal(MessageThreadLimits.MaxMessages, thread.Messages.Count);
        Assert.StartsWith("#06 ", thread.Messages[0].Text, StringComparison.Ordinal);
        Assert.StartsWith("#25 ", thread.Messages[^1].Text, StringComparison.Ordinal);
        Assert.Equal(thread.Messages.Select(m => m.SentAt).Order(), thread.Messages.Select(m => m.SentAt));
        Assert.All(thread.Messages, m => Assert.Equal(MessageThreadLimits.MaxTextLength, m.Text.Length));
        Assert.Equal(MessageThreadLimits.MaxSubjectLength, thread.Subject.Length);
    }

    [PostgresFact]
    public async Task AReconnectSupersedesAnInFlightSyncAndNeverLosesACacheGeneration()
    {
        // Arrange
        await using var test = await CreateAsync(postgres);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "First"));
        var accounts = test.Alice.AccountConnections();
        Task ReconnectAsync() =>
            InboxSyncScenarioTests.ReconnectAsync(test, alias, "alice", "synthetic-access-alice", DateTimeOffset.UtcNow.AddHours(1));

        // Act
        // A failure read with the replaced grant is discarded.
        test.Provider.BeforeInboxRead = async (_, _) =>
        {
            test.Provider.BeforeInboxRead = null;
            await ReconnectAsync();
            throw new AccountProviderException(AccountProviderFailure.Transient);
        };
        var failed = await Record.ExceptionAsync(() => test.SyncAsync(test.OwnerId, alias));
        var afterFailure = Assert.Single((await test.Inbox.GetOverviewAsync(new InboxQuery(), default)).Mailboxes);
        // Changes read with the replaced grant are discarded, and the next sync saves them with the current one.
        test.Provider.Deliver(mailbox, Message("b", "Second"));
        test.Provider.BeforeInboxRead = async (_, _) =>
        {
            test.Provider.BeforeInboxRead = null;
            await ReconnectAsync();
        };
        var superseded = await Record.ExceptionAsync(() => test.SyncAsync(test.OwnerId, alias));
        var afterSuperseded = (await test.Inbox.GetOverviewAsync(new InboxQuery(), default)).Messages.Select(m => m.MessageId).ToArray();
        await test.SyncAsync(test.OwnerId, alias);
        var afterRetry = (await test.Inbox.GetOverviewAsync(new InboxQuery(), default)).Messages.Select(m => m.MessageId).Order().ToArray();
        // A reconnect racing revocations never loses an increment, so no earlier generation is reused.
        var before = await InboxSyncScenarioTests.GenerationAsync(test, alias);
        await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(async _ =>
            {
                await using var scope = await test.Services.OpenUserAsync(test.OwnerId);
                await scope.AccountStore(ConnectedAccountProviders.Google)
                    .BumpCacheGenerationAsync(alias, default);
            })
            .Append(ReconnectAsync()));
        var afterRace = await InboxSyncScenarioTests.GenerationAsync(test, alias);
        // Disconnecting bumps the generation too, and the bump outlives the deleted connection and its Inbox.
        var removed = await accounts.RemoveAsync(alias, default);

        // Assert
        Assert.IsType<TransientJobException>(failed);
        Assert.Equal((InboxSyncStatus.Succeeded, null), (afterFailure.Status, afterFailure.LastError));
        Assert.Equal("connection_changed", Assert.IsType<TransientJobException>(superseded).ErrorCode);
        Assert.Equal(["a"], afterSuperseded);
        Assert.Equal(["a", "b"], afterRetry);
        Assert.Equal(before + 21, afterRace);
        Assert.Equal(ConnectedAccountProviders.Google, removed);
        Assert.Null(await accounts.GetStore(ConnectedAccountProviders.Google).GetCacheScopeAsync(alias, default));
        Assert.Empty((await test.Inbox.GetOverviewAsync(new InboxQuery(), default)).Messages);
        await using var db = await test.Services.GetRequiredService<OwnerContexts>().CreateDbContextAsync(test.OwnerId);
        Assert.Equal(before + 22, (await db.ConnectionCacheGenerations.SingleAsync(g => g.ConnectionId == alias)).Generation);
        Assert.Equal(0, Assert.Single(await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM mail.inbox_sync_states""").ToListAsync()));
    }

    [PostgresFact]
    public async Task ClassificationsAreSavedProtectedAndOnlyForTheContentThatWasRead()
    {
        // Arrange
        await using var test = await CreateAsync(postgres);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Graph, "alice-outlook");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "Old note"), Message("b", "Contract to sign"), Message("c", "Sale today only"));
        var handled = await test.Inbox.SetHandledAsync(alias, "a", true, default);
        var content = test.Alice.Mail.Content;
        var classifications = test.Alice.Mail.Classifications;

        // Act
        // Newest unhandled first; handled messages are never read for classification.
        var read = await content.ReadMessagesAsync(alias, 10, default);
        // PostgreSQL rejects half a surrogate pair, so rationales are cut and repaired by code point.
        await classifications.SaveAsync(alias, [
            new(read[0].Id, read[0].Subject, MailCategory.None, new string('a', 299) + "\U0001F600", MailSuggestion.Delete),
            new(read[1].Id, read[1].Subject, MailCategory.TakeAction, "Check this\uD83D", MailSuggestion.Keep)], default);
        // Another mailbox's scope can't save these IDs.
        await classifications.SaveAsync("other-alias", [new(read[1].Id, read[1].Subject, MailCategory.Reply, "Wrong mailbox.")], default);
        var messages = (await test.Inbox.GetOverviewAsync(new InboxQuery(), default)).Messages.ToDictionary(m => m.MessageId);
        string previewAtRest, rationaleAtRest, cursorAtRest;
        await using (var db = test.Factory.CreateDbContext())
        {
            previewAtRest = await Column(db, """SELECT "Preview" AS "Value" FROM mail.inbox_messages WHERE "ProviderMessageId" = 'b'""");
            rationaleAtRest = await Column(db, """SELECT "ClassificationRationale" AS "Value" FROM mail.inbox_messages WHERE "ProviderMessageId" = 'b'""");
            cursorAtRest = await Column(db, """SELECT "Cursor" AS "Value" FROM mail.inbox_sync_states""");
        }
        // A result for content that changed after it was read is not saved, and the changed message is read first again.
        var stale = (await content.ReadMessagesAsync(alias, 10, default)).Single(m => m.Id.EndsWith(":b", StringComparison.Ordinal));
        test.Provider.Deliver(mailbox, Message("b", "Contract withdrawn"));
        await test.SyncAsync(test.OwnerId, alias);
        await classifications.SaveAsync(alias, [new(stale.Id, stale.Subject, MailCategory.Reply, "Stale.")], default);

        // Assert
        Assert.True(handled);
        Assert.Equal(["Sale today only", "Contract to sign"], read.Select(m => m.Subject));
        Assert.Equal("Preview of Contract to sign", read[1].Body);
        Assert.Equal((InboxGroup.NeedsYou, "Take action", "Check this\uFFFD"), (messages["b"].Group, messages["b"].StatusLabel, messages["b"].Rationale));
        Assert.Equal((InboxGroup.SuggestedCleanup, MailSuggestion.Delete, new string('a', 299)),
            (messages["c"].Group, messages["c"].Suggestion, messages["c"].Rationale));
        Assert.Null(messages["a"].Attention);
        // Message content, rationales and cursors are saved protected.
        Assert.DoesNotContain("Contract", previewAtRest);
        Assert.DoesNotContain("Check this", rationaleAtRest);
        Assert.DoesNotContain("fake:", cursorAtRest);
        Assert.Null((await test.Inbox.GetOverviewAsync(new InboxQuery(), default)).Messages.Single(m => m.MessageId == "b").Attention);
        Assert.Equal("Contract withdrawn", (await content.ReadMessagesAsync(alias, 10, default))[0].Subject);
    }

    [PostgresFact]
    public async Task AClassificationWriteFailureRollsBackTheWholeBatch()
    {
        // Arrange
        await using var test = await CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Graph, "alice-outlook");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "First"), Message("b", "Second"));
        var messages = await test.Alice.Mail.Content.ReadMessagesAsync(alias, 2, default);
        var writes = 0;
        test.Faults.Arm(sql => sql.Contains("UPDATE mail.inbox_messages", StringComparison.Ordinal) && ++writes == 2);

        // Act
        var error = await Record.ExceptionAsync(() => test.Alice.Mail.Classifications.SaveAsync(alias, messages
            .Select(m => new MailClassification(m.Id, m.Subject, MailCategory.Reply, "Synthetic reason.")).ToArray(), default));

        // Assert
        Assert.Equal(2, messages.Count);
        Assert.NotNull(error);
        Assert.Equal(2, writes);
        Assert.All((await test.Inbox.GetOverviewAsync(new InboxQuery(), default)).Messages, message => Assert.Null(message.Attention));
    }

    [PostgresFact]
    public async Task UnreadableSavedPayloadsDegradePerMessageAndAFullRefreshReplacesThem()
    {
        // Arrange
        await using var test = await CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Graph, "alice-outlook");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "First"), Message("b", "Second"));
        await test.ClassifyAsync(test.OwnerId, alias, ("a", MailCategory.Reply, MailSuggestion.Keep), ("b", MailCategory.Reply, MailSuggestion.Keep));
        var content = test.Alice.Mail.Content;
        await using var db = test.Factory.CreateDbContext();

        // Act
        // Simulates values the current key ring can no longer decrypt.
        await db.Database.ExecuteSqlAsync($"""UPDATE mail.inbox_messages SET "ClassificationRationale" = 'not-ciphertext' WHERE "ProviderMessageId" = 'a'""");
        var degraded = (await test.Inbox.GetOverviewAsync(new InboxQuery(), default)).Messages.ToDictionary(m => m.MessageId);
        await db.Database.ExecuteSqlAsync($"""UPDATE mail.inbox_messages SET "Preview" = 'not-ciphertext' WHERE "ProviderMessageId" = 'b'""");
        await db.Database.ExecuteSqlAsync($"""UPDATE mail.inbox_sync_states SET "Cursor" = 'not-ciphertext'""");
        var unreadableBody = (await content.ReadMessageAsync(alias, "b", default))!.Body;
        // The unreadable cursor is replaced by a full snapshot.
        await test.SyncAsync(test.OwnerId, alias);
        var snapshotCursor = Assert.Single(test.Provider.InboxReads).Cursor;
        test.Provider.InboxReads.Clear();
        await test.SyncAsync(test.OwnerId, alias);

        // Assert
        Assert.Equal((MailCategory.Reply, "Explanation unavailable."), (degraded["a"].Attention, degraded["a"].Rationale));
        Assert.Equal("Reason.", degraded["b"].Rationale);
        Assert.Equal("", unreadableBody);
        Assert.Null(snapshotCursor);
        Assert.Equal("Preview of Second", (await content.ReadMessageAsync(alias, "b", default))!.Body);
        var messages = (await test.Inbox.GetOverviewAsync(new InboxQuery(), default)).Messages.ToDictionary(m => m.MessageId);
        // The unreadable preview couldn't prove "b" was unchanged, so it awaits a new classification; "a" keeps its own.
        Assert.Null(messages["b"].Attention);
        Assert.Equal(MailCategory.Reply, messages["a"].Attention);
        Assert.StartsWith("fake:", Assert.Single(test.Provider.InboxReads).Cursor, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task AnInboxSyncIsDueForEveryOwnersAccountWithoutAnActiveRecentOrReconnectSync()
    {
        // Arrange
        await using var test = await CreateAsync(postgres);
        var (aliceAlias, aliceMailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice-gmail");
        var (bobAlias, _) = await test.ConnectAsync(test.OtherOwnerId, ConnectedAccountProviders.Graph, "bob-outlook");
        var schedule = test.System.GetRequiredService<IAccountSyncDueConnections>();
        var recent = DateTimeOffset.UtcNow.AddMinutes(-15);
        (Guid, string)[] both = [.. new[] { (test.OwnerId, aliceAlias), (test.OtherOwnerId, bobAlias) }.OrderBy(d => d.Item2)];
        async Task<(Guid, string)[]> DueAsync(JobKind kind, DateTimeOffset dueBefore) =>
            [.. (await schedule.ListAsync(kind, dueBefore, default)).Select(d => (d.OwnerId, d.Alias)).OrderBy(d => d.Alias)];

        // Act
        var initially = await DueAsync(MailJobKinds.SyncInbox, recent);
        // A queued sync isn't due again; another kind on the same account still is.
        var alice = await test.Orchestrator.QueueAsync(new TabWorkRequest("alice-sync", "mail", "Sync", Kind: MailJobKinds.SyncInbox,
            ConnectionAlias: aliceAlias));
        var whileQueued = await DueAsync(MailJobKinds.SyncInbox, recent);
        var otherKind = await DueAsync(CalendarJobKinds.SyncCalendar, recent);
        // One that asked for a reconnect isn't due until the owner reconnects.
        test.Provider.SetFailure(aliceMailbox, AccountProviderFailure.ReconnectRequired);
        var reconnectRequest = await Record.ExceptionAsync(() => test.RunAsync(Guid.Parse(alice.Id)));
        var afterReconnectRequest = await DueAsync(MailJobKinds.SyncInbox, DateTimeOffset.UtcNow.AddMinutes(1));
        // A sync queued within the interval isn't due until the interval passes.
        await test.SyncAsync(test.OtherOwnerId, bobAlias);
        var withinInterval = await DueAsync(MailJobKinds.SyncInbox, recent);
        var afterInterval = await DueAsync(MailJobKinds.SyncInbox, DateTimeOffset.UtcNow.AddMinutes(1));

        // Assert
        Assert.Equal(both, initially);
        Assert.Equal([(test.OtherOwnerId, bobAlias)], whileQueued);
        Assert.Equal(both, otherKind);
        Assert.IsType<JobReconnectException>(reconnectRequest);
        Assert.Equal([(test.OtherOwnerId, bobAlias)], afterReconnectRequest);
        Assert.Empty(withinInterval);
        Assert.Equal([(test.OtherOwnerId, bobAlias)], afterInterval);
    }

    private static Dictionary<InboxGroup, int> Limit(InboxGroup group, int limit) => new() { [group] = limit };

    private static async Task<(int, int, int)> ThreadCountsAsync(InboxDatabaseTest test, string first, string second, string third)
    {
        var counts = (await test.Inbox.GetOverviewAsync(new InboxQuery(), default)).Messages.ToDictionary(m => m.MessageId, m => m.ThreadCount);
        return (counts[first], counts[second], counts[third]);
    }

    private static async Task<string> Column(TayOsDbContext db, string sql) =>
        Assert.Single(await db.Database.SqlQueryRaw<string>(sql).ToListAsync());
}
