using Microsoft.Agents.AI;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using IJobQueue = TayOs.Jobs.IJobQueue;
using TayOs.Tests.Fakes;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class InboxTriageDatabaseTests(PostgresFixture postgres)
{
    private const string NeedsReply = """
        {"summary":"Review the report.","messages":[{"id":"m1","category":"needs_you","why":"The sender asked for review.","actions":["Review report"]}]}
        """;
    private const string ThreadReply = """
        {"summary":"Discussion updated.","messages":[{"id":"m2","category":"fyi","why":"","actions":[]},
        {"id":"m3","category":"junk","why":"","actions":[]}]}
        """;

    [PostgresFact]
    public async Task WatchedFolderTriageUsesTheFolderAndFeedsNeedsYouAndTheBriefing()
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var folders = MailFolderSyncScenarioTests.FakeFolders.Standard();
        test.Provider.Folders = _ => folders;
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "graph", "mail");
        var run = new Harness(test, alias);
        var enabled = await run.EnableAsync();
        var selection = test.Alice.Mail.FolderSelection;
        var watched = await selection.SetWatchedAsync(alias, "receipts", true, default);
        folders.Add("receipts", InboxDatabaseTest.Message("a", "Review report"));
        await run.SyncAsync(true);
        await run.QueueAsync();
        var reader = new Reader(thread => [Message(Assert.Single(thread.Targets).Id, "Review report")]);
        var agent = new FakeAIAgent(NeedsReply);

        // Act
        await run.CompleteAsync(await run.ClaimAsync(), reader, agent);
        var today = await test.Inbox.GetTodayAsync(default);
        var briefing = await run.Briefs.ReadAsync(alias, default);
        var unwatched = await selection.SetWatchedAsync(alias, "receipts", false, default);

        // Assert
        Assert.True(enabled);
        Assert.Equal(MailFolderWatchResult.Saved, watched);
        var message = Assert.Single(today.NeedsYou.Messages);
        Assert.Equal(("a", "Receipts"), (message.MessageId, message.FolderName));
        var entry = Assert.Single(Assert.IsType<InboxBriefing>(briefing).Messages);
        Assert.Equal(("a", "Receipts"), (entry.Id, entry.FolderName));
        Assert.Equal(MailFolderWatchResult.Saved, unwatched);
        Assert.Empty((await test.Inbox.GetTodayAsync(default)).NeedsYou.Messages);
        Assert.Empty((await run.Briefs.ReadAsync(alias, default))!.Messages);
    }

    [PostgresFact]
    public async Task BackfillResumesAfterLeaseExpiryAndKeepsThePriorBriefingAndOwnerActions()
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "google", "mail");
        var (otherAlias, _) = await test.ConnectAsync(test.OtherOwnerId, "google", "mail");
        var run = new Harness(test, alias);
        var incomplete = true;
        var reads = new List<string>();
        var reader = new Reader(thread =>
        {
            reads.Add(thread.Key);
            if (thread.ConversationId is null) return [Message("a", "Review report")];
            if (incomplete) throw new AccountProviderException(AccountProviderFailure.Transient);
            return [Message("sent", "Sent before the two replies.", 0), Message("b", "Acknowledged", 1), Message("c", "Promotion", 2)];
        });
        var agent = new FakeAIAgent(NeedsReply, ThreadReply);
        string? briefingSql = null;

        // Act
        var beforeConsent = await run.QueueErrorAsync();
        var otherOwnerConsent = await run.Store.SetConsentAsync(otherAlias, Guid.NewGuid(), true, default);
        var enabled = await run.EnableAsync();
        var waitingForSync = (await run.StatusAsync()).WaitingForSync;
        await run.SyncAsync(true, InboxDatabaseTest.Message("a", "First"),
            InboxDatabaseTest.Message("b", "Second") with { ConversationId = "t" },
            InboxDatabaseTest.Message("c", "Third") with { ConversationId = "t" });
        var queued = await run.QueueAsync();
        var queuedAgain = await run.QueueAsync();
        var first = await run.ClaimAsync();
        var transient = await Record.ExceptionAsync(() => run.RunAsync(first, reader, agent));
        var prior = Assert.IsType<InboxBriefing>(await run.Briefs.ReadAsync(alias, default));
        var bobBriefing = await test.Bob.Mail.Briefings.ReadAsync(alias, default);
        var attention = (await test.Inbox.GetTodayAsync(default)).NeedsYou.Messages;
        var undo = await test.Inbox.DismissAsync(alias, "a", attention[0].ContentVersion, InboxDisposition.NotForMe, default);
        var dismissed = (await test.Inbox.GetTodayAsync(default)).NeedsYou.Messages;
        var undone = await test.Inbox.UndoDismissalAsync(undo!, default);
        var actionSaved = await run.Briefs.UpdateAsync(alias, prior.Revision, b => b with
        {
            Messages = [b.Messages[0] with { Actions = [new("Review report", true)] }]
        }, default);
        await using (var db = await test.Services.GetRequiredService<OwnerContexts>().CreateDbContextAsync(test.OwnerId))
        {
            await db.Jobs.Where(j => j.Id == first.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(j => j.LeaseUntil, DateTimeOffset.UnixEpoch));
        }
        var resumed = await run.ClaimAsync();
        incomplete = false;
        await test.ClassifyAsync(test.OwnerId, alias, ("b", MailCategory.Reply, MailSuggestion.Archive));
        var needsYouBeforeBriefing = (await test.Inbox.GetTodayAsync(default)).NeedsYou.Messages;
        await run.CompleteAsync(resumed, reader, agent);
        var completed = await run.StatusAsync();
        var afterCompletion = await run.QueueErrorAsync();
        test.Faults.ArmBefore(sql =>
        {
            if (!sql.Contains("ORDER BY", StringComparison.Ordinal) ||
                !sql.Contains("\"ProviderMessageId\"", StringComparison.Ordinal)) return false;
            briefingSql = sql;
            return true;
        }, () => Task.CompletedTask);
        var saved = Assert.IsType<InboxBriefing>(await run.Briefs.ReadAsync(alias, default));
        var needsYouAfterBriefing = (await test.Inbox.GetTodayAsync(default)).NeedsYou.Messages;
        var dismissFyi = await test.Inbox.DismissAsync(alias, "b", saved.Messages.Single(m => m.Id == "b").ContentVersion,
            InboxDisposition.NotForMe, default);

        // Assert
        Assert.Equal(Harness.NotDue, beforeConsent);
        Assert.False(otherOwnerConsent);
        Assert.True(enabled);
        Assert.True(waitingForSync);
        Assert.Equal(queued.Id, queuedAgain.Id);
        Assert.IsType<TransientJobException>(transient);
        // The messages read before the failure are published; the other owner sees nothing.
        Assert.Equal("a", Assert.Single(prior.Messages).Id);
        Assert.Empty(bobBriefing?.Messages ?? []);
        Assert.Equal("a", Assert.Single(attention).MessageId);
        Assert.IsType<InboxAttentionUndo>(undo);
        Assert.Empty(dismissed);
        Assert.True(undone);
        Assert.True(actionSaved);
        Assert.Equal(first.Id, resumed.Id);
        Assert.NotEqual(first.LeaseToken, resumed.LeaseToken);
        Assert.Contains(needsYouBeforeBriefing, m => m.MessageId == "b");
        Assert.Equal(["m:a", "t:t", "t:t"], reads);
        Assert.Equal(2, agent.Runs.Count);
        Assert.NotNull(completed.LastCompleteAtUtc);
        Assert.Equal(Harness.NotDue, afterCompletion);
        Assert.NotNull(briefingSql);
        Assert.DoesNotContain("\"Preview\"", briefingSql);
        Assert.Equal(["c", "b", "a"], saved.Messages.Select(m => m.Id));
        Assert.True(saved.Messages.Single(m => m.Id == "a").Actions[0].Done);
        Assert.Equal(BriefingSection.Fyi, saved.Messages.Single(m => m.Id == "b").Section);
        Assert.Equal(BriefingSection.Junk, saved.Messages.Single(m => m.Id == "c").Section);
        Assert.DoesNotContain(needsYouAfterBriefing, m => m.MessageId == "b");
        Assert.Null(dismissFyi);
        Assert.Equal(BriefingSection.Fyi, (await run.Briefs.ReadAsync(alias, default))!.Messages.Single(m => m.Id == "b").Section);
        var digest = Assert.IsType<InboxDigestSummary>(await run.Briefs.ReadDigestAsync(alias, default));
        Assert.Equal((true, 3), (digest.Automatic, digest.Total));
        var page = Assert.IsType<InboxBriefing>(await run.Briefs.ReadAutomaticPageAsync(alias, 1, 1, default));
        Assert.Equal("b", Assert.Single(page.Messages).Id);
    }

    [PostgresFact]
    public async Task UnchangedThreadsDoNotUseInferenceAndChangedContentMarksTheBriefingStale()
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "google", "mail");
        var run = new Harness(test, alias);
        await run.EnableAsync();
        await run.SyncAsync(true, InboxDatabaseTest.Message("a", "First"),
            InboxDatabaseTest.Message("b", "Second") with { ConversationId = "t" },
            InboxDatabaseTest.Message("c", "Third") with { ConversationId = "t" });
        var archivedText = "Sent before the two replies.";
        var reader = new Reader(thread => thread.ConversationId is null ? [Message("a", "Review report")]
            : [Message("sent", archivedText, 0), Message("b", "Acknowledged", 1), Message("c", "Promotion", 2)]);
        var agent = new FakeAIAgent(NeedsReply, ThreadReply, ThreadReply);
        await run.QueueAsync();
        await run.CompleteAsync(await run.ClaimAsync(), reader, agent);
        var briefing = Assert.IsType<InboxBriefing>(await run.Briefs.ReadAsync(alias, default));
        await run.Briefs.UpdateAsync(alias, briefing.Revision, b => b with
        {
            Messages = b.Messages.Select(m => m.Id == "a" ? m with { Actions = [new("Review report", true)] } : m).ToArray()
        }, default);
        // Only the out-of-Inbox message changes, and the single message can't be read in full.
        var newReader = new Reader(thread => thread.ConversationId is null ? throw new AccountProviderException(AccountProviderFailure.Incomplete)
            : [Message("sent", "Only this out-of-Inbox message changed.", 0), Message("b", "Acknowledged", 1), Message("c", "Promotion", 2)]);

        // Act
        await run.SyncAsync(false);
        await run.QueueAsync();
        await run.CompleteAsync(await run.ClaimAsync(), reader, agent);
        var runsWhenUnchanged = agent.Runs.Count;
        await run.SyncAsync(false);
        await run.QueueAsync();
        await run.CompleteAsync(await run.ClaimAsync(), newReader, agent);
        var error = (await run.StatusAsync()).Error;
        var after = Assert.IsType<InboxBriefing>(await run.Briefs.ReadAsync(alias, default));
        // The owner's move sticks until that message's content changes.
        var moved = await run.Briefs.UpdateAsync(alias, after.Revision, b => b with
        {
            Messages = b.Messages.Select(m => m.Id == "b" ? m with { Section = BriefingSection.NeedsYou } : m).ToArray()
        }, default);
        await run.SyncAsync(false, InboxDatabaseTest.Message("b", "New content") with { ConversationId = "t" });
        var changed = Assert.IsType<InboxBriefing>(await run.Briefs.ReadAsync(alias, default));

        // Assert
        Assert.Equal(2, runsWhenUnchanged);
        Assert.Equal(3, agent.Runs.Count);
        Assert.Contains("Only this out-of-Inbox message changed.", Assert.Single(agent.Runs[^1]).Text);
        Assert.Contains("could not be read in full", error);
        Assert.True(after.Messages.Single(m => m.Id == "a").Actions[0].Done);
        Assert.True(after.Messages.Single(m => m.Id == "a").Stale);
        Assert.False(after.Messages.Single(m => m.Id == "b").Stale);
        Assert.True(moved);
        Assert.Equal(BriefingSection.NeedsYou, changed.Messages.Single(m => m.Id == "b").Section);
        Assert.True(changed.Messages.Single(m => m.Id == "c").Stale);
    }

    [PostgresFact]
    public async Task ConsentRevokedDuringInferenceKeepsTheRealStoreFromPublishing()
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "graph", "mail");
        var run = new Harness(test, alias);
        var enabled = await run.EnableAsync();
        var grant = (await run.StatusAsync()).GrantRevision;
        await run.SyncAsync(true, InboxDatabaseTest.Message("a", "First"));
        await run.QueueAsync();
        var job = await run.ClaimAsync();
        var revoked = false;
        var agent = new FakeAIAgent((Func<CancellationToken, Task<AgentResponse>>)(async ct =>
        {
            revoked = await run.Store.SetConsentAsync(alias, grant, false, ct);
            return new(new ChatMessage(ChatRole.Assistant, NeedsReply));
        }));

        // Act
        var failure = await Record.ExceptionAsync(() => run.RunAsync(job, new Reader(_ => [Message("a", "Review report")]), agent));

        // Assert
        Assert.True(enabled);
        Assert.True(revoked);
        Assert.Equal("triage_superseded", Assert.IsType<JobFailedException>(failure).ErrorCode);
        Assert.Single(agent.Runs);
        Assert.Null(await run.Briefs.ReadAsync(alias, default));
    }

    [PostgresFact]
    public async Task LegacyConsentRequiresRenewalAndKeepsTheSavedBriefing()
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (run, alias, briefing, completedAt, _) = await LegacyConsentAsync(test);

        // Act
        await AgeConsentAsync(test, alias, default);
        var paused = await run.StatusAsync();
        var saved = await run.Briefs.ReadAsync(alias, default);
        var whilePaused = await run.QueueErrorAsync();
        var renewedConsent = await run.EnableAsync();
        var renewed = await run.StatusAsync();
        var afterRenewal = await run.QueueErrorAsync();

        // Assert
        Assert.False(paused.Enabled);
        Assert.True(paused.RequiresRenewal);
        Assert.Equal(completedAt, paused.LastCompleteAtUtc);
        Assert.Equal(briefing.JobId, Assert.IsType<InboxBriefing>(saved).JobId);
        Assert.True(Assert.Single(Assert.Single(saved.Messages).Actions).Done);
        Assert.Equal(Harness.NotDue, whilePaused);
        Assert.True(renewedConsent);
        Assert.True(renewed.Enabled);
        Assert.True(renewed.WaitingForSync);
        Assert.False(renewed.RequiresRenewal);
        Assert.Equal(Harness.NotDue, afterRenewal);
    }

    [PostgresFact]
    public async Task AJobQueuedUnderAnOutdatedConsentCannotReadMailAndTheRenewedSweepKeepsTheOwnersActions()
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (run, alias, _, _, queued) = await LegacyConsentAsync(test);
        await AgeConsentAsync(test, alias, default);
        await run.EnableAsync();

        // Act
        var stale = await test.ClaimAsync(queued.Id);
        var blocked = await Record.ExceptionAsync(() => run.RunAsync(stale,
            new Reader(_ => throw new InvalidOperationException("An old consent must not read mail.")), new FakeAIAgent()));
        var failure = Assert.IsType<JobFailedException>(blocked);
        var finished = await FinishAsync(test, stale, WorkItemStatus.Failed, failure.UserMessage!, failure.ErrorCode, null, TimeSpan.Zero, default);
        var retry = await run.Queue.RetryAsync(stale.Id, default);
        var beforeSync = await run.QueueErrorAsync();
        await run.SyncAsync(true);
        var renewedJob = await run.QueueAsync();
        await run.CompleteAsync(await run.ClaimAsync(), new Reader(_ => [Message("a", "Review report")]), new FakeAIAgent());

        // Assert
        Assert.Equal("triage_superseded", failure.ErrorCode);
        Assert.NotNull(failure.UserMessage);
        Assert.True(finished);
        Assert.Null(retry);
        Assert.Equal(Harness.NotDue, beforeSync);
        Assert.NotEqual(stale.Id, renewedJob.Id);
        Assert.True(Assert.Single(Assert.Single((await run.Briefs.ReadAsync(alias, default))!.Messages).Actions).Done);
    }

    [PostgresFact]
    public async Task ASuccessfulRetryContinuesTheSweep()
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "graph", "mail");
        var run = new Harness(test, alias);
        var enabled = await run.EnableAsync();
        await run.SyncAsync(true, Enumerable.Range(0, 9).Select(i => InboxDatabaseTest.Message($"m{i}", "Review report")).ToArray());
        await run.QueueAsync();
        var failed = await run.ClaimAsync();
        var reconnect = await FinishAsync(test, failed, WorkItemStatus.Reconnect, "Reconnect the mailbox.", "reconnect", null, TimeSpan.Zero, default);
        var agent = new FakeAIAgent(Enumerable.Repeat<object>(NeedsReply, 10).ToArray());
        var reader = new Reader(thread => [Message(Assert.Single(thread.Targets).Id, "Review report")]);

        // Act
        var failedError = (await run.StatusAsync()).Error;
        var whileFailed = await run.QueueErrorAsync();
        var retry = Assert.IsType<JobSnapshot>(await run.Queue.RetryAsync(failed.Id, default));
        var claimed = await run.ClaimAsync();
        await run.CompleteAsync(claimed, reader, agent);
        var status = await run.StatusAsync();

        // Assert
        Assert.True(enabled);
        Assert.True(reconnect);
        Assert.Equal("Reconnect the mailbox.", failedError);
        Assert.Equal(Harness.NotDue, whileFailed);
        Assert.Equal(retry.Id, claimed.Id);
        Assert.InRange(agent.Runs.Count, 1, 8);
        Assert.Equal((null, null), (status.Error, status.LastCompleteAtUtc));
    }

    [PostgresFact]
    public async Task ANewerSyncMustBeCheckedBeforeTheSweepIsFresh()
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "graph", "mail");
        var run = new Harness(test, alias);
        await run.EnableAsync();
        await run.SyncAsync(true, Enumerable.Range(0, 9).Select(i => InboxDatabaseTest.Message($"m{i}", "Review report")).ToArray());
        var agent = new FakeAIAgent(Enumerable.Repeat<object>(NeedsReply, 10).ToArray());
        var reader = new Reader(thread => [Message(Assert.Single(thread.Targets).Id, "Review report")]);
        await run.QueueAsync();
        await run.CompleteAsync(await run.ClaimAsync(), reader, agent);

        // Act
        await run.SyncAsync(false, InboxDatabaseTest.Message("m0", "Changed after the first batch"));
        await run.QueueAsync();
        await run.CompleteAsync(await run.ClaimAsync(), reader, agent);
        var runsAfterSweep = agent.Runs.Count;
        var notFresh = (await run.StatusAsync()).LastCompleteAtUtc;
        await run.QueueAsync();
        await run.CompleteAsync(await run.ClaimAsync(), reader, agent);
        await run.QueueAsync();
        await run.CompleteAsync(await run.ClaimAsync(), reader, agent);

        // Assert
        Assert.Equal(9, runsAfterSweep);
        Assert.Null(notFresh);
        Assert.Equal(10, agent.Runs.Count);
        Assert.NotNull((await run.StatusAsync()).LastCompleteAtUtc);
    }

    /// <summary>A completed briefing whose first action the owner marked done, and a queued sweep, under today's consent.</summary>
    private static async Task<(Harness Run, string Alias, InboxBriefing Briefing, DateTimeOffset CompletedAt, JobSnapshot Queued)>
        LegacyConsentAsync(InboxDatabaseTest test)
    {
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "graph", "mail");
        var run = new Harness(test, alias);
        Assert.True(await run.EnableAsync());
        await run.SyncAsync(true, InboxDatabaseTest.Message("a", "First"));
        await run.QueueAsync();
        await run.CompleteAsync(await run.ClaimAsync(), new Reader(_ => [Message("a", "Review report")]), new FakeAIAgent(NeedsReply));
        var briefing = Assert.IsType<InboxBriefing>(await run.Briefs.ReadAsync(alias, default));
        Assert.True(await run.Briefs.UpdateAsync(alias, briefing.Revision, b => b with
        {
            Messages = [b.Messages[0] with { Actions = [new("Review report", true)] }]
        }, default));
        var completedAt = Assert.IsType<DateTimeOffset>((await run.StatusAsync()).LastCompleteAtUtc);
        await run.SyncAsync(false);
        return (run, alias, briefing, completedAt, await run.QueueAsync());
    }

    private static ConversationMessage Message(string id, string body, int minute = 0) =>
        new(id, DateTimeOffset.UnixEpoch.AddMinutes(minute), "", "Report", body);

    private static async Task AgeConsentAsync(InboxDatabaseTest test, string alias, CancellationToken ct)
    {
        await using var db = await test.Services.GetRequiredService<OwnerContexts>().CreateDbContextAsync(test.OwnerId, ct);
        Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
            UPDATE mail.inbox_triage_states SET "ConsentVersion" = 1
            WHERE "OwnerId" = {test.OwnerId} AND "MailboxAlias" = {alias}
            """, ct));
    }

    // Binds as each account's conversation feature and reads with the account's own token source.
    private sealed class Reader(Func<TriageThread, IReadOnlyList<ConversationMessage>> messages)
    {
        public IConversationFeature Bind(IAccountFeatureContext context) => new Feature(messages, context);

        private sealed class Feature(Func<TriageThread, IReadOnlyList<ConversationMessage>> messages, IAccountFeatureContext context) : IConversationFeature
        {
            public async Task<IReadOnlyList<ConversationMessage>> ReadAsync(TriageThread thread, ProviderRequestCheck authorize,
                CancellationToken ct)
            {
                await authorize(ct);
                Assert.StartsWith("synthetic-access-", await context.Tokens.GetAsync(ct));
                await authorize(ct);
                return messages(thread);
            }
        }
    }

    private static async Task<bool> FinishAsync(InboxDatabaseTest test, JobSnapshot job, WorkItemStatus status,
        string message, string? error, JobResult? result, TimeSpan backoff, CancellationToken ct)
    {
        await using var system = await test.Services.GetRequiredService<IServiceScopeFactory>().CreateSystemScopeAsync();
        return await system.ServiceProvider.GetRequiredService<IJobLeaseStore>()
            .FinishAsync(job, status, message, error, result, backoff, ct);
    }

    private sealed class Harness(InboxDatabaseTest test, string alias)
    {
        public const string NotDue = "This mailbox no longer needs automatic triage.";
        private Guid Owner => test.OwnerId;
        public IInboxTriage Store => test.Alice.Mail.Triage;
        public IInboxBriefings Briefs => test.Alice.Mail.Briefings;
        public IJobQueue Queue => test.Alice.JobQueue;

        public async Task<InboxTriageStatus> StatusAsync() => Assert.IsType<InboxTriageStatus>(await Store.StatusAsync(alias, default));
        public async Task<bool> EnableAsync() => await Store.SetConsentAsync(alias, (await StatusAsync()).GrantRevision, true, default);

        /// <summary>Delivers <paramref name="messages"/> and runs the module's sync, which must read a snapshot when asked.</summary>
        public async Task SyncAsync(bool snapshot, params InboxMessage[] messages)
        {
            test.Provider.Deliver(test.Mailbox(Owner, alias), messages);
            var before = test.Provider.InboxReads.Count;
            Assert.Equal(0, (await test.SyncAsync(Owner, alias)).Result.FailedSteps);
            Assert.Equal(snapshot, test.Provider.InboxReads[before].Cursor is null);
        }

        public Task<JobSnapshot> QueueAsync() => Queue.EnqueueAsync(new(Guid.NewGuid().ToString("N"), "mail", "Automatic Inbox triage", Kind: MailJobKinds.TriageInbox, ConnectionAlias: alias), true, default);

        /// <summary>Tries to queue a sweep and returns why it was refused, or null if it was queued or failed another way.</summary>
        public async Task<string?> QueueErrorAsync() => (await Record.ExceptionAsync(QueueAsync) as InvalidOperationException)?.Message;

        public Task<JobSnapshot> ClaimAsync() => test.ClaimAsync();

        public Task<JobOutcome> RunAsync(JobSnapshot job, Reader reader, FakeAIAgent agent)
        {
            test.Provider.Conversations = reader.Bind;
            test.Agent = agent;
            return test.ExecuteAsync(job);
        }

        public async Task CompleteAsync(JobSnapshot job, Reader reader, FakeAIAgent agent)
        {
            var outcome = await RunAsync(job, reader, agent);
            Assert.True(await FinishAsync(test, job, WorkItemStatus.Completed, outcome.Message, null, outcome.Result, TimeSpan.Zero, default));
        }
    }
}
