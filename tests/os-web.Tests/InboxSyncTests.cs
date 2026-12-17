using System.Data.Common;
using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.AI;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Fakes;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class InboxSyncTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset Received = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    [PostgresFact]
    public async Task SemanticIndexFollowsSyncAndDeletesWithMessagesAndAccounts()
    {
        await using var test = await InboxTest.CreateAsync(postgres, embeddings: true);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        var (otherAlias, otherMailbox) = await test.ConnectAsync(test.OtherOwnerId, "google", "bob-gmail");
        test.Provider.Deliver(mailbox, Message("a", "Re:   Invoice"), Message("b", "Fwd: Invoice"));
        test.Provider.Deliver(otherMailbox, Message("a", "Private"));
        await test.SyncAsync(test.OwnerId, alias);
        await test.SyncAsync(test.OtherOwnerId, otherAlias);
        await test.WaitForEmbeddingsAsync(test.OwnerId, alias);
        await test.WaitForEmbeddingsAsync(test.OtherOwnerId, otherAlias);

        Assert.All(test.Embeddings.Inputs, text =>
        {
            Assert.Contains("Sender:", text);
            Assert.Contains("Subject:", text);
            Assert.Contains("Snippet:", text);
            Assert.DoesNotContain("Subject: Re:", text);
            Assert.DoesNotContain("Subject: Fwd:", text);
        });
        var store = test.Services.GetRequiredService<MessageEmbeddingStore>();
        Assert.Equal(["b"], await store.FindSimilarAsync(test.OwnerId, alias, "a", 10, default));
        Assert.Empty(await store.FindSimilarAsync(test.OwnerId, otherAlias, "a", 10, default));
        Assert.Empty(await store.FindSimilarAsync(test.OtherOwnerId, alias, "a", 10, default));

        test.Embeddings.Dimensions = 12;
        await test.RunAsync(test.OwnerId, alias, JobKind.EmbedMessages);
        await using (var db = await test.Factory.CreateDbContextAsync())
        {
            db.SetOwner(test.OwnerId);
            Assert.All(await db.MessageEmbeddings.ToListAsync(), e => Assert.Equal(12, e.Dimensions));
            await db.MessageEmbeddings.ExecuteUpdateAsync(update => update.SetProperty(e => e.Model, "previous-model"));
        }
        await test.RunAsync(test.OwnerId, alias, JobKind.EmbedMessages);
        test.Embeddings.Dimensions = 1536;
        await test.RunAsync(test.OwnerId, alias, JobKind.EmbedMessages);
        Assert.Equal(["b"], await store.FindSimilarAsync(test.OwnerId, alias, "a", 10, default));
        await using (var db = await test.Factory.CreateDbContextAsync())
        {
            db.SetOwner(test.OwnerId);
            Assert.All(await db.MessageEmbeddings.ToListAsync(), e =>
                Assert.Equal(("synthetic-v1", 1536), (e.Model, e.Dimensions)));
        }
        var beforeUpdate = test.Embeddings.Inputs.Count;
        test.Provider.Deliver(mailbox, Message("a", "Re: Revised invoice"));
        await test.SyncAsync(test.OwnerId, alias);
        await test.WaitForEmbeddingsAsync(test.OwnerId, alias);
        Assert.Equal(beforeUpdate + 2, test.Embeddings.Inputs.Count);
        await using (var db = await test.Factory.CreateDbContextAsync())
        {
            db.SetOwner(test.OwnerId);
            Assert.Equal(1, (await db.MessageEmbeddings.SingleAsync(e => e.ProviderMessageId == "a")).ContentVersion);
        }

        test.Provider.RemoveFromInbox(mailbox, "b");
        await test.SyncAsync(test.OwnerId, alias);
        await test.WaitForEmbeddingsAsync(test.OwnerId, alias);
        await using (var db = await test.Factory.CreateDbContextAsync())
        {
            db.SetOwner(test.OwnerId);
            Assert.Equal(["a"], (await db.MessageEmbeddings.ToListAsync()).Select(e => e.ProviderMessageId));
        }
        await test.Services.GetRequiredService<ConnectedAccountStore>().RemoveAsync(test.OwnerId, alias, default);
        Assert.Empty(await store.FindSimilarAsync(test.OwnerId, alias, "a", 10, default));
        Assert.Null(await test.Inbox.GetCursorAsync(test.OwnerId, alias, default));
        Assert.Empty((await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages);
        Assert.Empty(await test.Orchestrator.GetAllAsync(test.OwnerId));
        Assert.NotEmpty(await test.Orchestrator.GetAllAsync(test.OtherOwnerId));
        await using (var db = await test.Factory.CreateDbContextAsync())
        {
            db.SetOwner(test.OtherOwnerId);
            Assert.Single(await db.MessageEmbeddings.ToListAsync());
        }
    }

    [PostgresTheory]
    [InlineData(HttpStatusCode.TooManyRequests, false, 2, WorkItemStatus.Completed)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false, 2, WorkItemStatus.Completed)]
    [InlineData(null, false, 2, WorkItemStatus.Completed)]
    [InlineData(null, true, 2, WorkItemStatus.Completed)]
    [InlineData(HttpStatusCode.Unauthorized, false, 1, WorkItemStatus.Failed)]
    public async Task EmbeddingJobRetriesOnlyTransientProviderFailures(HttpStatusCode? responseStatus, bool timeout,
        int expectedAttempts, WorkItemStatus expectedStatus)
    {
        using var endpoint = new FakeEmbeddingEndpoint(async ct =>
        {
            if (timeout)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            return responseStatus is { } status
                ? new HttpResponseMessage(status) { ReasonPhrase = "Synthetic private provider detail" }
                : throw new HttpRequestException("Synthetic private transport detail");
        });
        using var client = new HttpClient(endpoint) { Timeout = TimeSpan.FromSeconds(1) };
        using var generator = new EndpointEmbeddingGenerator(client, InboxTest.SyntheticEmbeddingSettings);
        await using var test = await InboxTest.CreateAsync(postgres, maxAttempts: 2, embeddingGenerator: generator);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "google", "synthetic-gmail");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "Synthetic Inbox item"));

        var result = await test.RunAsync(test.OwnerId, alias, JobKind.EmbedMessages);

        Assert.Equal(expectedStatus, result.Status);
        Assert.Equal(expectedAttempts, endpoint.Attempts);
        await using var db = await test.Factory.CreateDbContextAsync();
        db.SetOwner(test.OwnerId);
        var job = await db.Jobs.SingleAsync();
        Assert.Equal(expectedAttempts, job.Attempts);
        Assert.Equal(expectedStatus == WorkItemStatus.Completed ? 1 : 0, await db.MessageEmbeddings.CountAsync());
        if (expectedStatus == WorkItemStatus.Failed)
        {
            Assert.Equal("embedding_request_rejected", job.Error);
            Assert.DoesNotContain("Synthetic private", job.Message);
        }
    }

    [PostgresFact]
    public async Task CancellingAnEmbeddingJobDoesNotRetryTheProviderCall()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var endpoint = new FakeEmbeddingEndpoint(async ct =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("The test provider call should have been cancelled.");
        });
        using var client = new HttpClient(endpoint);
        using var generator = new EndpointEmbeddingGenerator(client, InboxTest.SyntheticEmbeddingSettings);
        await using var test = await InboxTest.CreateAsync(postgres, maxAttempts: 2, embeddingGenerator: generator);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "google", "synthetic-gmail");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "Synthetic Inbox item"));
        var job = await test.Orchestrator.QueueAsync(test.OwnerId, new TabWorkRequest("cancel-embedding", "mail", "Index Inbox",
            Kind: JobKind.EmbedMessages, ConnectionAlias: alias));

        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(await test.Orchestrator.CancelAsync(test.OwnerId, job.Id));
        Assert.Equal(WorkItemStatus.Cancelled, (await test.WaitAsync(test.OwnerId, job.Id)).Status);
        Assert.Equal(1, endpoint.Attempts);
        await using var db = await test.Factory.CreateDbContextAsync();
        db.SetOwner(test.OwnerId);
        Assert.Empty(await db.MessageEmbeddings.ToListAsync());
    }

    [PostgresFact]
    public async Task SyncTakesASnapshotThenAppliesIncrementalChangesWithoutProviderWrites()
    {
        await using var test = await InboxTest.CreateAsync(postgres);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        test.Provider.InboxPageSize = 2;
        test.Provider.Deliver(mailbox, Message("a", "Invoice"), Message("b", "Lunch?"), Message("c", "Newsletter"));

        Assert.Equal(WorkItemStatus.Completed, (await test.SyncAsync(test.OwnerId, alias)).Status);
        Assert.DoesNotContain(await test.Orchestrator.GetAllAsync(test.OwnerId), j => j.Kind == JobKind.EmbedMessages);
        var first = await test.Inbox.GetOverviewAsync(test.OwnerId, default);
        Assert.Equal(["a", "b", "c"], first.Messages.Select(m => m.MessageId).Order());
        var status = Assert.Single(first.Mailboxes);
        Assert.Equal(InboxSyncStatus.Succeeded, status.Status);
        Assert.NotNull(status.LastSuccessAtUtc);

        // Taylor OS state survives later syncs; a classification is cleared only when the content changes.
        Assert.True(await test.Inbox.SetHandledAsync(test.OwnerId, alias, "a", true, default));
        await test.ClassifyAsync(test.OwnerId, alias, ("b", MailCategory.Reply, MailSuggestion.Keep), ("c", MailCategory.None, MailSuggestion.Archive));
        Assert.Equal(MailCategory.Reply, (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.Single(m => m.MessageId == "b").Attention);

        test.Provider.Deliver(mailbox, Message("d", "New request"), Message("b", "Lunch moved"));
        test.Provider.RemoveFromInbox(mailbox, "c");
        Assert.Equal(WorkItemStatus.Completed, (await test.SyncAsync(test.OwnerId, alias)).Status);

        var second = (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.ToDictionary(m => m.MessageId);
        Assert.Equal(["a", "b", "d"], second.Keys.Order());
        Assert.NotNull(second["a"].HandledAtUtc);
        Assert.Equal("Lunch moved", second["b"].Subject);
        Assert.Null(second["b"].Attention);
        Assert.Contains(test.Provider.InboxReads, r => r.Cursor?.StartsWith("fake:", StringComparison.Ordinal) == true);
        Assert.All(test.Provider.InboxReads, r => Assert.Equal("synthetic-access", r.AccessToken));
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [PostgresFact]
    public async Task ExpiredCursorIsResetAndTheSnapshotIsRebuilt()
    {
        await using var test = await InboxTest.CreateAsync(postgres);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, "graph", "alice-outlook");
        test.Provider.Deliver(mailbox, Message("a", "Keep"), Message("b", "Gone while expired"));
        await test.SyncAsync(test.OwnerId, alias);

        test.Provider.RemoveFromInbox(mailbox, "b");
        test.Provider.ExpireCursors(mailbox);
        var item = await test.SyncAsync(test.OwnerId, alias);

        Assert.Equal(WorkItemStatus.Completed, item.Status);
        Assert.Contains("after a full refresh", Assert.Single(item.Summaries).Value);
        Assert.Equal(["a"], (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.Select(m => m.MessageId));
        var state = await test.ReadStateAsync(test.OwnerId, alias);
        Assert.Equal(1, state.CursorResets);
        Assert.Equal(InboxSyncStatus.Succeeded, state.Status);
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [PostgresFact]
    public async Task FailedRefreshKeepsTheLastGoodSnapshotAndCursor()
    {
        await using var test = await InboxTest.CreateAsync(postgres);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        test.Provider.Deliver(mailbox, Message("a", "First"));
        await test.SyncAsync(test.OwnerId, alias);
        var good = await test.ReadStateAsync(test.OwnerId, alias);

        // The first page of the refresh succeeds and the second fails; nothing from the refresh is saved.
        test.Provider.InboxPageSize = 1;
        test.Provider.Deliver(mailbox, Message("b", "Second"), Message("c", "Third"));
        test.Provider.RemoveFromInbox(mailbox, "a");
        test.Provider.FailInboxReadAfter(mailbox, 1, EmailProviderFailure.Transient);
        Assert.Equal(WorkItemStatus.Failed, (await test.SyncAsync(test.OwnerId, alias)).Status);

        Assert.Equal(["a"], (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.Select(m => m.MessageId));
        var failed = await test.ReadStateAsync(test.OwnerId, alias);
        Assert.Equal(InboxSyncStatus.Failed, failed.Status);
        Assert.Equal(good.Cursor, failed.Cursor);
        Assert.Equal(good.LastSuccessAtUtc, failed.LastSuccessAtUtc);
        Assert.NotNull(failed.LastError);

        var accounts = test.Services.GetRequiredService<ConnectedAccountStore>();
        Assert.Equal(0, (await accounts.GetCacheScopeAsync(test.OwnerId, alias, default))!.Value.Generation);
        test.Provider.SetFailure(mailbox, EmailProviderFailure.ReconnectRequired);
        Assert.Equal(WorkItemStatus.Reconnect, (await test.SyncAsync(test.OwnerId, alias)).Status);
        Assert.Equal(InboxSyncStatus.Reconnect, (await test.ReadStateAsync(test.OwnerId, alias)).Status);
        Assert.Single((await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages);
        // A rejected grant makes the connection's cached content unreachable.
        Assert.Equal(1, (await accounts.GetCacheScopeAsync(test.OwnerId, alias, default))!.Value.Generation);
        Assert.Null(await accounts.GetCacheScopeAsync(Guid.NewGuid(), alias, default));

        test.Provider.SetFailure(mailbox, null);
        Assert.Equal(WorkItemStatus.Completed, (await test.SyncAsync(test.OwnerId, alias)).Status);
        Assert.Equal(["b", "c"], (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.Select(m => m.MessageId).Order());
        Assert.Empty(test.Provider.AttemptedWrites);

        // Disconnecting bumps the generation too, and the bump outlives the deleted connection.
        Assert.Equal("google", await accounts.RemoveAsync(test.OwnerId, alias, default));
        Assert.Null(await accounts.GetCacheScopeAsync(test.OwnerId, alias, default));
        await using var db = await test.Factory.CreateDbContextAsync();
        db.SetOwner(test.OwnerId);
        Assert.Equal(2, (await db.ConnectionCacheGenerations.SingleAsync(g => g.ConnectionId == alias)).Generation);
    }

    [PostgresFact]
    public async Task ChangesThatCannotBeSavedAreReportedAndKeepTheLastGoodSnapshot()
    {
        await using var test = await InboxTest.CreateAsync(postgres);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        test.Provider.Deliver(mailbox, Message("a", "First"));
        await test.SyncAsync(test.OwnerId, alias);
        var good = await test.ReadStateAsync(test.OwnerId, alias);

        test.Provider.Deliver(mailbox, Message("b", "Second"), Message("c", "Third") with { Sender = new string('x', 300) });
        Assert.Equal(WorkItemStatus.Failed, (await test.SyncAsync(test.OwnerId, alias)).Status);

        Assert.Equal(["a"], (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.Select(m => m.MessageId));
        var failed = await test.ReadStateAsync(test.OwnerId, alias);
        Assert.Equal((InboxSyncStatus.Failed, good.Cursor, good.LastSuccessAtUtc), (failed.Status, failed.Cursor, failed.LastSuccessAtUtc));
        Assert.Contains("could not save", failed.LastError, StringComparison.Ordinal);
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [PostgresFact]
    public async Task OwnersNeverSeeEachOthersMessagesCursorsOrClassifications()
    {
        await using var test = await InboxTest.CreateAsync(postgres);
        var (aliceAlias, aliceMailbox) = await test.ConnectAsync(test.OwnerId, "google", "same-provider-subject");
        var (bobAlias, bobMailbox) = await test.ConnectAsync(test.OtherOwnerId, "google", "same-provider-subject");
        test.Provider.Deliver(aliceMailbox, Message("shared-id", "Alice's message"));
        test.Provider.Deliver(bobMailbox, Message("shared-id", "Bob's message"), Message("bob-only", "Bob only"));
        await test.SyncAsync(test.OwnerId, aliceAlias);
        await test.SyncAsync(test.OtherOwnerId, bobAlias);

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
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Orchestrator.QueueAsync(test.OwnerId,
            new TabWorkRequest("steal", "mail", "Sync", Kind: JobKind.SyncInbox, ConnectionAlias: bobAlias)));
    }

    [PostgresFact]
    public async Task CopilotClassificationReadsTheSyncedInboxAndSavesOnlyUnchangedContent()
    {
        await using var test = await InboxTest.CreateAsync(postgres);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, "graph", "alice-outlook");
        test.Provider.Deliver(mailbox, Message("a", "Old note"), Message("b", "Contract to sign"), Message("c", "Sale today only"));
        await test.SyncAsync(test.OwnerId, alias);
        Assert.True(await test.Inbox.SetHandledAsync(test.OwnerId, alias, "a", true, default));

        // Newest unhandled first: m1 is "c", m2 is "b". The handled message is never sent.
        test.Agent = new FakeAIAgent("""
            {"classifications":[{"id":"m1","category":"none","suggestion":"delete","reason":"Promotion."},
            {"id":"m2","category":"take_action","suggestion":"keep","reason":"Needs a signature."}]}
            """);
        var item = await test.RunAsync(test.OwnerId, alias, JobKind.ClassifyMessages);

        Assert.Equal(WorkItemStatus.Completed, item.Status);
        var prompt = Assert.Single(Assert.Single(test.Agent.Runs)).Text;
        Assert.DoesNotContain("Old note", prompt);
        Assert.DoesNotContain(alias, prompt);
        var messages = (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.ToDictionary(m => m.MessageId);
        Assert.Equal((InboxGroup.NeedsYou, "Take action"), (messages["b"].Group, messages["b"].StatusLabel));
        Assert.Equal((InboxGroup.SuggestedCleanup, MailSuggestion.Delete), (messages["c"].Group, messages["c"].Suggestion));
        Assert.Null(messages["a"].Attention);
        Assert.Equal("Needs a signature.", messages["b"].Rationale);
        await using (var db = await test.Factory.CreateDbContextAsync())
        {
            db.SetOwner(test.OwnerId);
            var stored = await db.InboxMessages.SingleAsync(m => m.ProviderMessageId == "b");
            Assert.DoesNotContain("Preview of Contract to sign", stored.Preview);
            Assert.DoesNotContain("Needs a signature.", stored.ClassificationRationale);
            Assert.DoesNotContain("fake:", (await db.InboxSyncStates.SingleAsync()).Cursor);
        }

        // A result for content that changed after it was read is not saved.
        var read = await test.Inbox.ReadMessagesAsync(test.OwnerId, alias, 10, default);
        test.Provider.Deliver(mailbox, Message("b", "Contract withdrawn"));
        await test.SyncAsync(test.OwnerId, alias);
        await test.Inbox.SaveAsync(test.OwnerId, alias, read.Where(m => m.Id.EndsWith(":b", StringComparison.Ordinal))
            .Select(m => new MailClassification(m.Id, m.Subject, MailCategory.Reply, "Stale.")).ToList(), default);
        Assert.Null((await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.Single(m => m.MessageId == "b").Attention);
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [PostgresFact]
    public async Task ClassificationWriteFailureRollsBackTheWholeBatch()
    {
        await using var test = await InboxTest.CreateAsync(postgres);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, "graph", "alice-outlook");
        test.Provider.Deliver(mailbox, Message("a", "First"), Message("b", "Second"));
        await test.SyncAsync(test.OwnerId, alias);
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
    public async Task UnreadableSavedPayloadsDegradePerMessageAndAFullRefreshReplacesThem()
    {
        await using var test = await InboxTest.CreateAsync(postgres);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, "graph", "alice-outlook");
        test.Provider.Deliver(mailbox, Message("a", "First"), Message("b", "Second"));
        await test.SyncAsync(test.OwnerId, alias);
        await test.ClassifyAsync(test.OwnerId, alias, ("a", MailCategory.Reply, MailSuggestion.Keep), ("b", MailCategory.Reply, MailSuggestion.Keep));
        await using var db = await test.Factory.CreateDbContextAsync();
        // Simulates values the current key ring can no longer decrypt.
        await db.Database.ExecuteSqlAsync($"""UPDATE inbox_messages SET "ClassificationRationale" = 'not-ciphertext' WHERE "ProviderMessageId" = 'a'""");

        var messages = (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.ToDictionary(m => m.MessageId);
        Assert.Equal((MailCategory.Reply, InboxStore.UnreadableRationale), (messages["a"].Attention, messages["a"].Rationale));
        Assert.Equal("Reason.", messages["b"].Rationale);

        await db.Database.ExecuteSqlAsync($"""UPDATE inbox_messages SET "Preview" = 'not-ciphertext' WHERE "ProviderMessageId" = 'b'""");
        await db.Database.ExecuteSqlAsync($"""UPDATE inbox_sync_states SET "Cursor" = 'not-ciphertext'""");
        Assert.Null(await test.Inbox.GetCursorAsync(test.OwnerId, alias, default));
        Assert.Equal("", (await test.Inbox.ReadMessagesAsync(test.OwnerId, alias, 10, default)).Single(m => m.Id.EndsWith(":b", StringComparison.Ordinal)).Body);

        var reads = test.Provider.InboxReads.Count;
        Assert.Equal(WorkItemStatus.Completed, (await test.SyncAsync(test.OwnerId, alias)).Status);
        Assert.Null(test.Provider.InboxReads[reads].Cursor);
        Assert.StartsWith("fake:", await test.Inbox.GetCursorAsync(test.OwnerId, alias, default), StringComparison.Ordinal);
        var bodies = (await test.Inbox.ReadMessagesAsync(test.OwnerId, alias, 10, default)).ToDictionary(m => m.Id.Split(':', 3)[2], m => m.Body);
        Assert.Equal("Preview of Second", bodies["b"]);
        messages = (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.ToDictionary(m => m.MessageId);
        // The unreadable preview couldn't prove "b" was unchanged, so it awaits a new classification; "a" keeps its own.
        Assert.Null(messages["b"].Attention);
        Assert.Equal(MailCategory.Reply, messages["a"].Attention);
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [PostgresFact]
    public async Task AnAccessTokenThatExpiresMidSyncIsRefreshedOnceBeforeRequiringReconnect()
    {
        await using var test = await InboxTest.CreateAsync(postgres);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        test.Provider.InboxPageSize = 1;
        test.Provider.Deliver(mailbox, Message("a", "First"), Message("b", "Second"), Message("c", "Third"));
        // The token was valid when the sync started and expires after the first page.
        test.Provider.BeforeInboxRead = (_, _) =>
        {
            test.Provider.RejectedAccessTokens.Add("synthetic-access");
            return Task.CompletedTask;
        };

        Assert.Equal(WorkItemStatus.Completed, (await test.SyncAsync(test.OwnerId, alias)).Status);
        Assert.Equal(["synthetic-refresh"], test.TokenEndpoint.RefreshTokens);
        Assert.Equal(["synthetic-access", "refreshed-1", "refreshed-1", "refreshed-1"], test.Provider.InboxReads.Select(r => r.AccessToken));
        Assert.Equal(["a", "b", "c"], (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.Select(m => m.MessageId).Order());
        var grant = await test.Services.GetRequiredService<ConnectedAccountStore>().GetGrantAsync(test.OwnerId, alias, default);
        Assert.Equal("refreshed-1", grant!.Tokens.AccessToken);

        // A token that is still rejected after one refresh means the grant itself is no longer valid.
        test.Provider.BeforeInboxRead = null;
        test.Provider.SetFailure(mailbox, EmailProviderFailure.ReconnectRequired);
        Assert.Equal(WorkItemStatus.Reconnect, (await test.SyncAsync(test.OwnerId, alias)).Status);
        Assert.Equal(2, test.TokenEndpoint.RefreshTokens.Count);
        Assert.Equal(InboxSyncStatus.Reconnect, (await test.ReadStateAsync(test.OwnerId, alias)).Status);
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [PostgresFact]
    public async Task ASyncWithASupersededGrantCannotOverwriteAReconnect()
    {
        await using var test = await InboxTest.CreateAsync(postgres);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        test.Provider.Deliver(mailbox, Message("a", "First"));
        await test.SyncAsync(test.OwnerId, alias);
        var store = test.Services.GetRequiredService<ConnectedAccountStore>();

        async Task ReconnectAsync()
        {
            var revision = (await store.GetGrantAsync(test.OwnerId, alias, default))!.Revision;
            Assert.Equal("reconnected", await store.SaveAsync(test.OwnerId, "google", new ReconnectTarget(alias, revision),
                new ProviderAccount("alice-gmail", "alice-gmail@example.test"),
                new DelegatedTokens("new-access", "new-refresh", DateTimeOffset.UtcNow.AddHours(1), InboxTest.GoogleClientId), default));
        }

        // The old grant's sync is rejected after the user reconnected; its Reconnect is discarded.
        test.Provider.BeforeInboxRead = async (_, _) =>
        {
            test.Provider.BeforeInboxRead = null;
            await ReconnectAsync();
            test.Provider.SetFailure(mailbox, EmailProviderFailure.ReconnectRequired);
        };
        Assert.Equal(WorkItemStatus.Reconnect, (await test.SyncAsync(test.OwnerId, alias)).Status);
        Assert.Equal(InboxSyncStatus.Succeeded, (await test.ReadStateAsync(test.OwnerId, alias)).Status);
        test.Provider.SetFailure(mailbox, null);

        // Changes read with the old grant are not applied either; the next attempt reads with the new grant.
        test.Provider.Deliver(mailbox, Message("b", "Second"));
        test.Provider.BeforeInboxRead = async (_, _) =>
        {
            test.Provider.BeforeInboxRead = null;
            await ReconnectAsync();
        };
        Assert.Equal(WorkItemStatus.Failed, (await test.SyncAsync(test.OwnerId, alias)).Status);
        Assert.Equal(["a"], (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.Select(m => m.MessageId));
        Assert.Equal(WorkItemStatus.Completed, (await test.SyncAsync(test.OwnerId, alias)).Status);
        Assert.Equal(["a", "b"], (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.Select(m => m.MessageId).Order());
        Assert.Equal("new-access", test.Provider.InboxReads[^1].AccessToken);
        // Each reconnect (and the rejected old grant) bumped the connection's cache generation.
        Assert.Equal(3, (await store.GetCacheScopeAsync(test.OwnerId, alias, default))!.Value.Generation);

        // A reconnect racing revocations never loses an increment, so no earlier generation is reused.
        var racing = Enumerable.Range(0, 20).Select(_ => store.BumpCacheGenerationAsync(test.OwnerId, alias, default)).Append(ReconnectAsync());
        await Task.WhenAll(racing);
        Assert.Equal(24, (await store.GetCacheScopeAsync(test.OwnerId, alias, default))!.Value.Generation);
    }

    [PostgresFact]
    public async Task ATransientDatabaseFailureWhileSavingIsRetriedByTheJobQueue()
    {
        await using var test = await InboxTest.CreateAsync(postgres, maxAttempts: 2);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        test.Provider.Deliver(mailbox, Message("a", "First"));
        test.Faults.Arm(sql => sql.Contains("INSERT INTO inbox_messages", StringComparison.Ordinal));

        Assert.Equal(WorkItemStatus.Completed, (await test.SyncAsync(test.OwnerId, alias)).Status);
        Assert.Equal(2, test.Provider.InboxReads.Count);
        Assert.Equal(["a"], (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.Select(m => m.MessageId));
        Assert.Equal(InboxSyncStatus.Succeeded, (await test.ReadStateAsync(test.OwnerId, alias)).Status);
    }

    [PostgresFact]
    public async Task CancellingASyncIsRecordedWithoutChangingTheSavedInbox()
    {
        await using var test = await InboxTest.CreateAsync(postgres);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        test.Provider.Deliver(mailbox, Message("a", "First"));
        await test.SyncAsync(test.OwnerId, alias);
        var good = await test.ReadStateAsync(test.OwnerId, alias);

        test.Provider.Deliver(mailbox, Message("b", "Second"));
        var queued = await test.Orchestrator.QueueAsync(test.OwnerId, new TabWorkRequest("cancel-me", "mail", "Sync",
            Kind: JobKind.SyncInbox, ConnectionAlias: alias));
        test.Provider.BeforeInboxRead = async (_, ct) =>
        {
            Assert.True(await test.Orchestrator.CancelAsync(test.OwnerId, queued.Id, default));
            await Task.Delay(Timeout.Infinite, ct);
        };

        Assert.Equal(WorkItemStatus.Cancelled, (await test.WaitAsync(test.OwnerId, queued.Id)).Status);
        var cancelled = await test.ReadStateAsync(test.OwnerId, alias);
        Assert.Equal((InboxSyncStatus.Cancelled, good.Cursor, good.LastSuccessAtUtc), (cancelled.Status, cancelled.Cursor, cancelled.LastSuccessAtUtc));
        Assert.True(cancelled.LastAttemptAtUtc > good.LastAttemptAtUtc);
        Assert.Contains("cancelled", cancelled.LastError, StringComparison.Ordinal);
        Assert.Equal(["a"], (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.Select(m => m.MessageId));
    }

    [PostgresFact]
    public async Task InboxWritesRequireTheCurrentGrantAndAHeldLease()
    {
        await using var test = await InboxTest.CreateAsync(postgres, startWorker: false);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        var batch = new InboxSyncBatch([Message("a", "First")], [], true, "cursor", false);

        var queued = await test.Orchestrator.QueueAsync(test.OwnerId, new TabWorkRequest("lease", "mail", "Sync",
            Kind: JobKind.SyncInbox, ConnectionAlias: alias));
        var queue = test.Services.GetRequiredService<PostgresJobQueue>();
        var execution = new JobExecution((await queue.ClaimAsync(default))!, queue);
        var fence = await test.ReadFenceAsync(test.OwnerId, alias, execution.Lease);
        var stale = fence with { GrantRevision = Guid.NewGuid() };
        var lost = fence with { Lease = execution.Lease with { Token = Guid.NewGuid() } };
        Assert.Equal(InboxWriteResult.ConnectionChanged, (await test.Inbox.ApplyAsync(test.OwnerId, alias, batch, stale, default)).Result);
        Assert.Equal(InboxWriteResult.LeaseLost, (await test.Inbox.ApplyAsync(test.OwnerId, alias, batch, lost, default)).Result);
        Assert.False(await test.Inbox.RecordFailureAsync(test.OwnerId, alias, InboxSyncStatus.Reconnect, "x", stale, default));
        Assert.False(await test.Inbox.RecordFailureAsync(test.OwnerId, alias, InboxSyncStatus.Failed, "x", lost, default));
        Assert.False(await test.Inbox.RecordFailureAsync(test.OwnerId, alias, InboxSyncStatus.Cancelled, "x", fence,
            default, onlyIfCancelRequested: true));

        await test.Orchestrator.CancelAsync(test.OwnerId, queued.Id);
        Assert.Equal(InboxWriteResult.CancelRequested,
            (await test.Inbox.ApplyAsync(test.OwnerId, alias, batch, fence, default)).Result);
        Assert.Empty((await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages);
        await using (var db = test.Factory.CreateDbContext())
        {
            Assert.False(await db.InboxSyncStates.IgnoreQueryFilters().AnyAsync());
            await db.Database.ExecuteSqlAsync($"""UPDATE jobs SET "LeaseUntil" = clock_timestamp() - interval '1 second' WHERE "Id" = {execution.Id}""");
        }
        Assert.Equal(InboxWriteResult.LeaseLost,
            (await test.Inbox.ApplyAsync(test.OwnerId, alias, batch, fence, default)).Result);
    }

    [PostgresFact]
    public async Task OverviewFiltersAndSortsBeforeLimitingAndPagesThroughOlderMessages()
    {
        await using var test = await InboxTest.CreateAsync(postgres, startWorker: false);
        var (gmail, _) = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        var (outlook, _) = await test.ConnectAsync(test.OwnerId, "graph", "alice-outlook");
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
    public async Task ARationaleCutThroughAnEmojiIsStillSaved()
    {
        await using var test = await InboxTest.CreateAsync(postgres, startWorker: false);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "First"));
        var read = Assert.Single(await test.Inbox.ReadMessagesAsync(test.OwnerId, alias, 10, default));

        await test.Inbox.SaveAsync(test.OwnerId, alias,
            [new MailClassification(read.Id, read.Subject, MailCategory.Reply, new string('a', 299) + "\U0001F600", MailSuggestion.Keep)], default);
        var saved = Assert.Single((await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages);
        Assert.Equal((MailCategory.Reply, new string('a', 299)), (saved.Attention, saved.Rationale));

        await test.Inbox.SaveAsync(test.OwnerId, alias,
            [new MailClassification(read.Id, read.Subject, MailCategory.Verify, "Check this\uD83D", MailSuggestion.Keep)], default);
        Assert.Equal("Check this\uFFFD", Assert.Single((await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages).Rationale);
    }

    [PostgresFact]
    public async Task SchedulerOnlyEnqueuesDueSyncJobs()
    {
        await using var test = await InboxTest.CreateAsync(postgres, startWorker: false);
        var (aliceAlias, _) = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        var (bobAlias, _) = await test.ConnectAsync(test.OtherOwnerId, "graph", "bob-outlook");
        var scheduler = test.Services.GetRequiredService<InboxSyncScheduler>();

        Assert.Equal(2, await scheduler.EnqueueDueAsync(default));
        Assert.Equal(0, await scheduler.EnqueueDueAsync(default));
        Assert.Empty(test.Provider.InboxReads);

        var aliceJobs = await test.Orchestrator.GetAllAsync(test.OwnerId);
        var job = Assert.Single(aliceJobs);
        Assert.Equal((JobKind.SyncInbox, aliceAlias, WorkItemStatus.Queued), (job.Kind, job.ConnectionAlias, job.Status));
        Assert.Equal(bobAlias, Assert.Single(await test.Orchestrator.GetAllAsync(test.OtherOwnerId)).ConnectionAlias);
    }

    internal static InboxMessage Message(string id, string subject, bool isRead = false) =>
        new(id, $"Sender {id} <{id}@example.test>", subject, Received.AddMinutes(id[0]), isRead, $"Preview of {subject}");

    internal sealed class InboxTest(PostgresTestDatabase database) : IAsyncDisposable
    {
        public ServiceProvider Services { get; private set; } = null!;
        public Guid OwnerId { get; private set; }
        public Guid OtherOwnerId { get; private set; }
        internal const string GoogleClientId = "synthetic-client.apps.googleusercontent.com";
        public FakeEmailProvider Provider { get; } = new();
        public DeterministicEmbeddingGenerator Embeddings { get; } = new();
        internal static readonly EmbeddingSettings SyntheticEmbeddingSettings =
            new("https://unused.example.test/embeddings", "synthetic-v1", "synthetic", null);
        public FaultInterceptor Faults { get; } = new();
        public FakeTokenEndpoint TokenEndpoint { get; } = new();
        private IDbContextFactory<TayOsDbContext>? _factory;
        public IDbContextFactory<TayOsDbContext> Factory => _factory ??= database.CreateContextFactory(Faults);
        public int MaxAttempts { get; private set; } = 1;
        public InboxStore Inbox => Services.GetRequiredService<InboxStore>();
        public IAgentOrchestratorService Orchestrator => Services.GetRequiredService<IAgentOrchestratorService>();
        private JobWorker? _worker;

        public static async Task<InboxTest> CreateAsync(PostgresFixture postgres, bool startWorker = true, int maxAttempts = 1, bool embeddings = false,
            IEmbeddingGenerator<string, Embedding<float>>? embeddingGenerator = null)
        {
            var test = new InboxTest(await postgres.CreateAppMigratedAsync()) { MaxAttempts = maxAttempts };
            try
            {
                var users = new AppUserStore(test.Factory, TimeProvider.System);
                test.OwnerId = await users.ResolveAsync("https://login.example.test", "alice", null, default);
                test.OtherOwnerId = await users.ResolveAsync("https://login.example.test", "bob", null, default);
                test.Services = test.BuildServices(embeddingGenerator ?? (embeddings ? test.Embeddings : null));
                if (startWorker)
                {
                    test._worker = test.Services.GetRequiredService<JobWorker>();
                    await test._worker.StartAsync(default);
                }
                return test;
            }
            catch
            {
                await test.DisposeAsync();
                throw;
            }
        }

        private ServiceProvider BuildServices(IEmbeddingGenerator<string, Embedding<float>>? embeddingGenerator)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.Configure<JobRunnerOptions>(options =>
            {
                options.PollInterval = TimeSpan.FromMilliseconds(50);
                options.LeaseDuration = TimeSpan.FromSeconds(10);
                options.MaxAttempts = MaxAttempts;
                options.RetryDelay = TimeSpan.FromMilliseconds(20);
            });
            services.Configure<InboxSyncOptions>(_ => { });
            services.AddSingleton(Factory);
            services.AddSingleton<OwnerScopedDbContextFactory>();
            services.AddSingleton<JobSignals>();
            services.AddSingleton<PostgresJobQueue>();
            services.AddSingleton<IJobQueue>(provider => provider.GetRequiredService<PostgresJobQueue>());
            services.AddSingleton<IInboxSyncScheduleStore>(provider => provider.GetRequiredService<PostgresJobQueue>());
            services.AddSingleton<IAgentOrchestratorService, PostgresAgentOrchestrator>();
            services.AddSingleton<JobWorker>();
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            services.AddSingleton<ProtectedCache>();
            // A synthetic Gmail registration so token refresh can run; its token endpoint is the fake below.
            services.AddSingleton(new ConnectedAccountSettings(key => key switch
            {
                "GOOGLE_CLIENT_ID" => GoogleClientId,
                "GOOGLE_CLIENT_SECRET" => "synthetic-secret",
                "TAYOS_CONNECTED_ACCOUNTS_ORIGIN" => "https://tayos.example.test",
                _ => null
            }));
            services.AddSingleton<ConnectedAccountStore>();
            services.AddSingleton<IConnectedAccountStore>(provider => provider.GetRequiredService<ConnectedAccountStore>());
            services.AddSingleton<InboxStore>();
            services.AddSingleton<IInboxStore>(provider => provider.GetRequiredService<InboxStore>());
            services.AddSingleton<InboxSyncScheduler>();
            services.AddHttpClient(SyncInboxJobHandler.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => TokenEndpoint);
            services.AddKeyedSingleton<IEmailProvider>("google", Provider);
            services.AddKeyedSingleton<IEmailProvider>("graph", Provider);
            services.AddScoped<SyncInboxJobHandler>();
            if (embeddingGenerator is not null)
            {
                services.AddSingleton(embeddingGenerator);
                services.AddTayOsEmbeddings(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["EMBEDDINGS_ENDPOINT"] = SyntheticEmbeddingSettings.Endpoint,
                    ["EMBEDDINGS_MODEL"] = SyntheticEmbeddingSettings.Model,
                    ["EMBEDDINGS_KEY"] = SyntheticEmbeddingSettings.Key
                }).Build());
                services.AddSingleton<MessageEmbeddingStore>();
                services.AddSingleton<IMessageEmbeddingStore>(provider => provider.GetRequiredService<MessageEmbeddingStore>());
            }
            services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, SyncInboxJobHandler>(JobKind.SyncInbox, replaySafe: true));
            services.AddSingleton<IAgentFactory>(_ => new FakeAgentFactory(Agent));
            services.Configure<CopilotOptions>(options => options.RunTimeout = TimeSpan.FromSeconds(10));
            services.AddSingleton<IMailContentSource>(provider => provider.GetRequiredService<InboxStore>());
            services.AddSingleton<IMailClassificationStore>(provider => provider.GetRequiredService<InboxStore>());
            services.AddScoped<MailAgentRunner>();
            services.AddScoped<ClassifyMessagesJobHandler>();
            services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, ClassifyMessagesJobHandler>(JobKind.ClassifyMessages, replaySafe: true));
            return services.BuildServiceProvider(validateScopes: true);
        }

        public async Task<(string Alias, EmailMailbox Mailbox)> ConnectAsync(Guid ownerId, string provider, string subject)
        {
            var store = Services.GetRequiredService<ConnectedAccountStore>();
            Assert.Equal("connected", await store.SaveAsync(ownerId, provider, null, new ProviderAccount(subject, $"{subject}@example.test"),
                new DelegatedTokens("synthetic-access", "synthetic-refresh", DateTimeOffset.UtcNow.AddHours(1), GoogleClientId), default));
            var account = (await store.ListAsync(ownerId, default)).Single(a => a.Provider == provider && a.DisplayName == $"{subject}@example.test");
            return (account.Id, Provider.Seed(ownerId, subject, $"{subject}@example.test"));
        }

        public FakeAIAgent Agent { get; set; } = new();

        public async Task<InboxWriteFence> ReadFenceAsync(Guid ownerId, string alias, JobLease lease) =>
            new((await Services.GetRequiredService<ConnectedAccountStore>().GetGrantAsync(ownerId, alias, default))!.Revision, lease);

        public async Task<T> WithSyntheticLeaseAsync<T>(Guid ownerId, string alias, Func<InboxWriteFence, Task<T>> write)
        {
            var id = Guid.NewGuid();
            var token = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            await using var db = Factory.CreateDbContext();
            db.SetOwner(ownerId);
            db.Jobs.Add(new Job
            {
                OwnerId = ownerId, Id = id, ExecutionId = id, Kind = JobKind.SyncInbox, ConnectionAlias = alias,
                Lane = $"fixture:{id:N}", IdempotencyKey = $"fixture:{id:N}", Payload = "{}",
                CreatedAt = now, UpdatedAt = now, AvailableAt = now, Status = WorkItemStatus.Running,
                LeaseToken = token, LeaseUntil = now.AddMinutes(2)
            });
            await db.SaveChangesAsync();
            try
            {
                return await write(await ReadFenceAsync(ownerId, alias, new JobLease(ownerId, id, token)));
            }
            finally
            {
                await db.Jobs.Where(job => job.Id == id).ExecuteDeleteAsync();
            }
        }

        public async Task SeedAsync(Guid ownerId, string alias, params InboxMessage[] messages)
        {
            var batch = new InboxSyncBatch(messages, [], true, "cursor", false);
            var result = await WithSyntheticLeaseAsync(ownerId, alias, fence => Inbox.ApplyAsync(ownerId, alias, batch, fence, default));
            Assert.Equal(InboxWriteResult.Saved, result.Result);
        }

        public Task<WorkItemProgress> SyncAsync(Guid ownerId, string alias) => RunAsync(ownerId, alias, JobKind.SyncInbox);

        public async Task WaitForEmbeddingsAsync(Guid ownerId, string alias)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (true)
            {
                var job = (await Orchestrator.GetAllAsync(ownerId, timeout.Token))
                    .FirstOrDefault(j => j.Kind == JobKind.EmbedMessages && j.ConnectionAlias == alias);
                if (job is { IsTerminal: true })
                {
                    Assert.Equal(WorkItemStatus.Completed, job.Status);
                    return;
                }
                await Task.Delay(50, timeout.Token);
            }
        }

        public async Task ClassifyAsync(Guid ownerId, string alias, params (string Id, MailCategory Category, MailSuggestion Suggestion)[] results)
        {
            var read = await Inbox.ReadMessagesAsync(ownerId, alias, 50, default);
            await Inbox.SaveAsync(ownerId, alias, results.Select(result =>
            {
                var message = read.Single(m => m.Id.EndsWith(":" + result.Id, StringComparison.Ordinal));
                return new MailClassification(message.Id, message.Subject, result.Category, "Reason.", result.Suggestion);
            }).ToList(), default);
        }

        public async Task<WorkItemProgress> RunAsync(Guid ownerId, string alias, JobKind kind)
        {
            var queued = await Orchestrator.QueueAsync(ownerId, new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail", kind.ToString(),
                Kind: kind, ConnectionAlias: alias));
            return await WaitAsync(ownerId, queued.Id);
        }

        public async Task<WorkItemProgress> WaitAsync(Guid ownerId, string id)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (true)
            {
                var item = await Orchestrator.GetByIdAsync(ownerId, id, timeout.Token);
                if (item is { IsTerminal: true })
                {
                    return item;
                }
                await Task.Delay(50, timeout.Token);
            }
        }

        public async Task<InboxSyncState> ReadStateAsync(Guid ownerId, string alias)
        {
            await using var db = Factory.CreateDbContext();
            db.SetOwner(ownerId);
            return await db.InboxSyncStates.AsNoTracking().SingleAsync(s => s.MailboxAlias == alias);
        }

        public async ValueTask DisposeAsync()
        {
            if (_worker is not null)
            {
                await _worker.StopAsync(default);
            }
            if (Services is not null)
            {
                await Services.DisposeAsync();
            }
            await database.DisposeAsync();
        }
    }

    private sealed class FakeEmbeddingEndpoint(Func<CancellationToken, Task<HttpResponseMessage>> firstResponse) : HttpMessageHandler
    {
        private int _attempts;
        public int Attempts => Volatile.Read(ref _attempts);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Interlocked.Increment(ref _attempts) == 1
                ? firstResponse(cancellationToken)
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"index":0,"embedding":[1,0]}]}""")
                });
    }

    /// <summary>Throws a transient PostgreSQL failure for the next matching commands, like a dropped connection.</summary>
    internal sealed class FaultInterceptor : DbCommandInterceptor
    {
        private Func<string, bool>? _match;
        private int _remaining;

        public void Arm(Func<string, bool> match, int times = 1) => (_match, _remaining) = (match, times);

        private void ThrowIfArmed(DbCommand command)
        {
            if (_match is { } match && _remaining > 0 && match(command.CommandText) && Interlocked.Decrement(ref _remaining) >= 0)
            {
                throw new NpgsqlException("Simulated transient failure.", new TimeoutException());
            }
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            ThrowIfArmed(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            ThrowIfArmed(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>The OAuth token endpoint for refresh grants. Any other request fails: tests never use the network.</summary>
    internal sealed class FakeTokenEndpoint : HttpMessageHandler
    {
        public List<string> RefreshTokens { get; } = [];
        public bool Reject { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Post || request.RequestUri?.AbsoluteUri != "https://oauth2.googleapis.com/token")
            {
                throw new InvalidOperationException("Tests never reach the network.");
            }
            var form = System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(cancellationToken));
            Assert.Equal("refresh_token", form["grant_type"]);
            RefreshTokens.Add(form["refresh_token"]!);
            return Reject
                ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":"invalid_grant"}""") }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"access_token":"refreshed-{{RefreshTokens.Count}}","token_type":"Bearer","expires_in":3600}""")
                };
        }
    }
}
