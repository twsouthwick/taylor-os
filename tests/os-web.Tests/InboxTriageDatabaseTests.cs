using System.Text.Json;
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
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var folders = MailFolderSyncScenarioTests.FakeFolders.Standard();
        test.Provider.Folders = _ => folders;
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "graph", "mail");
        var run = new Harness(test, alias);
        Assert.True(await run.EnableAsync());
        var selection = test.Alice.GetRequiredService<IMailFolderSelection>();
        Assert.Equal(MailFolderWatchResult.Saved, await selection.SetWatchedAsync(alias, "receipts", true, default));
        folders.Add("receipts", InboxDatabaseTest.Message("a", "Review report"));
        await run.SyncAsync(true);
        await run.QueueAsync();

        var reader = new Reader(thread => [Message(Assert.Single(thread.Targets).Id, "Review report")]);
        var agent = new FakeAIAgent(NeedsReply);
        await run.CompleteAsync(await run.ClaimAsync(), reader, agent);

        var prompt = Assert.Single(Assert.Single(agent.Runs)).Text;
        var json = prompt[prompt.IndexOf('\n')..];
        using var data = JsonDocument.Parse(json);
        Assert.Equal("Receipts", data.RootElement.GetProperty("folders").GetProperty("m1").GetString());
        var today = await test.Inbox.GetTodayAsync(default);
        var message = Assert.Single(today.NeedsYou.Messages);
        Assert.Equal(("a", "Receipts"), (message.MessageId, message.FolderName));
        var briefing = Assert.IsType<InboxBriefing>(await run.Briefs.ReadAsync(alias, default));
        var entry = Assert.Single(briefing.Messages);
        Assert.Equal(("a", "Receipts"), (entry.Id, entry.FolderName));

        Assert.Equal(MailFolderWatchResult.Saved, await selection.SetWatchedAsync(alias, "receipts", false, default));
        Assert.Empty((await test.Inbox.GetTodayAsync(default)).NeedsYou.Messages);
        Assert.Empty((await run.Briefs.ReadAsync(alias, default))!.Messages);
    }

    [PostgresFact]
    public async Task BackfillResumesAfterLeaseExpiryAndUnchangedThreadsDoNotUseInference()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "google", "mail");
        var (otherAlias, _) = await test.ConnectAsync(test.OtherOwnerId, "google", "mail");
        var run = new Harness(test, alias);
        await run.AssertNotDueAsync();
        Assert.False(await run.Store.SetConsentAsync(otherAlias, Guid.NewGuid(), true, default));
        Assert.True(await run.EnableAsync());
        Assert.True((await run.StatusAsync()).WaitingForSync);
        await run.SyncAsync(true, InboxDatabaseTest.Message("a", "First"),
            InboxDatabaseTest.Message("b", "Second") with { ConversationId = "t" },
            InboxDatabaseTest.Message("c", "Third") with { ConversationId = "t" });
        var queued = await run.QueueAsync();
        Assert.Equal(queued.Id, (await run.QueueAsync()).Id);
        var first = await run.ClaimAsync();
        var incomplete = true;
        var archivedText = "Sent before the two replies.";
        var reads = new List<string>();
        var reader = new Reader(thread =>
        {
            reads.Add(thread.Key);
            if (thread.ConversationId is null) return [Message("a", "Review report")];
            if (incomplete) throw new AccountProviderException(AccountProviderFailure.Transient);
            return [Message("sent", archivedText, 0), Message("b", "Acknowledged", 1), Message("c", "Promotion", 2)];
        });
        var agent = new FakeAIAgent(NeedsReply, ThreadReply, ThreadReply);
        await Assert.ThrowsAsync<TransientJobException>(() => run.RunAsync(first, reader, agent));
        var prior = Assert.IsType<InboxBriefing>(await run.Briefs.ReadAsync(alias, default));
        Assert.Equal("a", Assert.Single(prior.Messages).Id);
        Assert.Empty((await test.Bob.GetRequiredService<IInboxBriefings>().ReadAsync(alias, default))?.Messages ?? []);
        var today = await test.Inbox.GetTodayAsync(default);
        var attention = Assert.Single(today.NeedsYou.Messages);
        Assert.Equal("a", attention.MessageId);
        var undo = Assert.IsType<InboxAttentionUndo>(await test.Inbox.DismissAsync(alias, "a", attention.ContentVersion,
            InboxDisposition.NotForMe, default));
        Assert.Empty((await test.Inbox.GetTodayAsync(default)).NeedsYou.Messages);
        Assert.True(await test.Inbox.UndoDismissalAsync(undo, default));
        Assert.True(await run.Briefs.UpdateAsync(alias, prior.Revision, b => b with
        {
            Messages = [b.Messages[0] with { Actions = [new("Review report", true)] }]
        }, default));

        await using (var db = await test.Services.GetRequiredService<OwnerContexts>().CreateDbContextAsync(test.OwnerId))
        {
            await db.Jobs.Where(j => j.Id == first.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(j => j.LeaseUntil, DateTimeOffset.UnixEpoch));
        }
        var resumed = await run.ClaimAsync();
        Assert.Equal(first.Id, resumed.Id);
        Assert.NotEqual(first.LeaseToken, resumed.LeaseToken);
        incomplete = false;
        await test.ClassifyAsync(test.OwnerId, alias, ("b", MailCategory.Reply, MailSuggestion.Archive));
        Assert.Contains((await test.Inbox.GetTodayAsync(default)).NeedsYou.Messages, m => m.MessageId == "b");
        await run.CompleteAsync(resumed, reader, agent);
        Assert.Equal(["m:a", "t:t", "t:t"], reads);
        Assert.Equal(2, agent.Runs.Count);
        Assert.NotNull((await run.StatusAsync()).LastCompleteAtUtc);
        await run.AssertNotDueAsync();
        string? briefingSql = null;
        test.Faults.ArmBefore(sql =>
        {
            if (!sql.Contains("ORDER BY", StringComparison.Ordinal) ||
                !sql.Contains("\"ProviderMessageId\"", StringComparison.Ordinal)) return false;
            briefingSql = sql;
            return true;
        }, () => Task.CompletedTask);
        var saved = Assert.IsType<InboxBriefing>(await run.Briefs.ReadAsync(alias, default));
        Assert.NotNull(briefingSql);
        Assert.DoesNotContain("\"Preview\"", briefingSql);
        Assert.Equal(["c", "b", "a"], saved.Messages.Select(m => m.Id));
        Assert.True(saved.Messages.Single(m => m.Id == "a").Actions[0].Done);
        Assert.Equal(BriefingSection.Fyi, saved.Messages.Single(m => m.Id == "b").Section);
        Assert.Equal(BriefingSection.Junk, saved.Messages.Single(m => m.Id == "c").Section);
        Assert.DoesNotContain((await test.Inbox.GetTodayAsync(default)).NeedsYou.Messages, m => m.MessageId == "b");
        Assert.Null(await test.Inbox.DismissAsync(alias, "b", saved.Messages.Single(m => m.Id == "b").ContentVersion,
            InboxDisposition.NotForMe, default));
        Assert.Equal(BriefingSection.Fyi, (await run.Briefs.ReadAsync(alias, default))!.Messages.Single(m => m.Id == "b").Section);
        var digest = Assert.IsType<InboxDigestSummary>(await run.Briefs.ReadDigestAsync(alias, default));
        Assert.Equal((true, 3), (digest.Automatic, digest.Total));
        var page = Assert.IsType<InboxBriefing>(await run.Briefs.ReadAutomaticPageAsync(alias, 1, 1, default));
        Assert.Equal("b", Assert.Single(page.Messages).Id);

        await run.SyncAsync(false);
        await run.QueueAsync();
        await run.CompleteAsync(await run.ClaimAsync(), reader, agent);
        Assert.Equal(2, agent.Runs.Count);

        archivedText = "Only this out-of-Inbox message changed.";
        var newReader = new Reader(thread => thread.ConversationId is null ? throw new AccountProviderException(AccountProviderFailure.Incomplete)
            : [Message("sent", archivedText, 0), Message("b", "Acknowledged", 1), Message("c", "Promotion", 2)]);
        await run.SyncAsync(false);
        await run.QueueAsync();
        await run.CompleteAsync(await run.ClaimAsync(), newReader, agent);
        Assert.Equal(3, agent.Runs.Count);
        Assert.Contains(archivedText, Assert.Single(agent.Runs[^1]).Text);
        Assert.Contains("could not be read in full", (await run.StatusAsync()).Error);
        var after = Assert.IsType<InboxBriefing>(await run.Briefs.ReadAsync(alias, default));
        Assert.True(after.Messages.Single(m => m.Id == "a").Actions[0].Done);
        Assert.True(after.Messages.Single(m => m.Id == "a").Stale);
        Assert.False(after.Messages.Single(m => m.Id == "b").Stale);
        Assert.True(await run.Briefs.UpdateAsync(alias, after.Revision, b => b with
        {
            Messages = b.Messages.Select(m => m.Id == "b" ? m with { Section = BriefingSection.NeedsYou } : m).ToArray()
        }, default));
        await run.SyncAsync(false, InboxDatabaseTest.Message("b", "New content") with { ConversationId = "t" });
        var changed = Assert.IsType<InboxBriefing>(await run.Briefs.ReadAsync(alias, default));
        Assert.Equal(BriefingSection.NeedsYou, changed.Messages.Single(m => m.Id == "b").Section);
        Assert.True(changed.Messages.Single(m => m.Id == "c").Stale);
    }

    [PostgresFact]
    public async Task ConsentAndGrantAreRecheckedBeforeDispatchAndBeforePublication()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "graph", "mail");
        var run = new Harness(test, alias);
        Assert.True(await run.EnableAsync());
        await run.SyncAsync(true, InboxDatabaseTest.Message("a", "First"));
        await run.QueueAsync();
        var job = await run.ClaimAsync();
        var status = await run.StatusAsync();
        var reader = new Reader(_ => [Message("a", "Review report")],
            () => run.Store.SetConsentAsync(alias, status.GrantRevision, false, default));
        var agent = new FakeAIAgent(NeedsReply);
        var revoked = await Assert.ThrowsAsync<JobFailedException>(() => run.RunAsync(job, reader, agent));
        Assert.Equal("triage_superseded", revoked.ErrorCode);
        Assert.Empty(agent.Runs);
        Assert.Null(await run.Briefs.ReadAsync(alias, default));
        Assert.True(await FinishAsync(test, job, WorkItemStatus.Completed, "Done.", null, null, TimeSpan.Zero, default));

        Assert.True(await run.EnableAsync());
        await run.SyncAsync(true, InboxDatabaseTest.Message("a", "First"));
        await run.QueueAsync();
        var duringStartup = await run.ClaimAsync();
        test.OnAgentStart = ct => run.Store.SetConsentAsync(alias, status.GrantRevision, false, ct);
        var startupRevoked = await Assert.ThrowsAsync<JobFailedException>(
            () => run.RunAsync(duringStartup, new Reader(_ => [Message("a", "Review report")]), agent));
        test.OnAgentStart = null;
        Assert.Equal("triage_superseded", startupRevoked.ErrorCode);
        Assert.Empty(agent.Runs);
        Assert.Null(await run.Briefs.ReadAsync(alias, default));
        Assert.True(await FinishAsync(test, duringStartup, WorkItemStatus.Completed, "Done.", null, null, TimeSpan.Zero, default));

        Assert.True(await run.EnableAsync());
        await run.SyncAsync(true, InboxDatabaseTest.Message("a", "First"));
        await run.QueueAsync();
        var beforeSave = await run.ClaimAsync();
        async Task<AgentResponse> RevokeDuringInference(CancellationToken ct)
        {
            Assert.True(await run.Store.SetConsentAsync(alias, status.GrantRevision, false, ct));
            return new(new ChatMessage(ChatRole.Assistant, NeedsReply));
        }
        var dispatched = new FakeAIAgent((Func<CancellationToken, Task<AgentResponse>>)RevokeDuringInference);
        var validReader = new Reader(_ => [Message("a", "Review report")]);
        var rejected = await Assert.ThrowsAsync<JobFailedException>(() => run.RunAsync(beforeSave, validReader, dispatched));
        Assert.Equal("triage_superseded", rejected.ErrorCode);
        Assert.Single(dispatched.Runs);
        Assert.Null(await run.Briefs.ReadAsync(alias, default));
        Assert.True(await FinishAsync(test, beforeSave, WorkItemStatus.Completed, "Done.", null, null, TimeSpan.Zero, default));

        Assert.True(await run.EnableAsync());
        await run.SyncAsync(true, InboxDatabaseTest.Message("a", "First"));
        await run.QueueAsync();
        var queuedBeforeReconnect = await run.ClaimAsync();
        var accounts = test.Services.For<AccountConnections>(test.OwnerId);
        var grant = (await accounts.GetGrantAsync(alias, default))!;
        Assert.Equal("reconnected", await accounts.SaveAsync("graph", new(alias, grant.Revision),
            new("mail", "mail"), grant.Tokens, default));
        var superseded = await Assert.ThrowsAsync<JobFailedException>(() => run.RunAsync(queuedBeforeReconnect, validReader, agent));
        Assert.Equal("triage_superseded", superseded.ErrorCode);
        Assert.False((await run.StatusAsync()).Enabled);
        Assert.Empty(agent.Runs);
        Assert.Null(await run.Briefs.ReadAsync(alias, default));
    }

    [PostgresFact]
    public async Task UpgradingRequiresRenewedConsentAndKeepsTheSavedBriefing()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "graph", "mail");
        var run = new Harness(test, alias);
        Assert.True(await run.EnableAsync());
        await run.SyncAsync(true, InboxDatabaseTest.Message("a", "First"));
        await run.QueueAsync();
        var reader = new Reader(_ => [Message("a", "Review report")]);
        await run.CompleteAsync(await run.ClaimAsync(), reader, new FakeAIAgent(NeedsReply));
        var briefing = Assert.IsType<InboxBriefing>(await run.Briefs.ReadAsync(alias, default));
        Assert.True(await run.Briefs.UpdateAsync(alias, briefing.Revision, b => b with
        {
            Messages = [b.Messages[0] with { Actions = [new("Review report", true)] }]
        }, default));
        var completedAt = Assert.IsType<DateTimeOffset>((await run.StatusAsync()).LastCompleteAtUtc);
        await run.SyncAsync(false);
        var queued = await run.QueueAsync();

        var options = new DbContextOptionsBuilder<MailMigrationsDbContext>();
        new PostgresDatabaseProvider(test.Factory, test.Services).Configure(options);
        await using (var mail = new MailMigrationsDbContext(options.Options, test.Services.GetServices<IDbModelBuilderPlugin>()))
        {
            await mail.Database.MigrateAsync("20261224101844_StoreMessageBodiesAndSent");
            await mail.Database.MigrateAsync();
        }

        var paused = await run.StatusAsync();
        Assert.False(paused.Enabled);
        Assert.True(paused.RequiresRenewal);
        Assert.Equal(completedAt, paused.LastCompleteAtUtc);
        var saved = Assert.IsType<InboxBriefing>(await run.Briefs.ReadAsync(alias, default));
        Assert.Equal(briefing.JobId, saved.JobId);
        Assert.True(Assert.Single(Assert.Single(saved.Messages).Actions).Done);
        await run.AssertNotDueAsync();

        Assert.True(await run.EnableAsync());
        var renewed = await run.StatusAsync();
        Assert.True(renewed.Enabled);
        Assert.True(renewed.WaitingForSync);
        Assert.False(renewed.RequiresRenewal);
        await run.AssertNotDueAsync();

        var stale = await test.ClaimAsync(queued.Id);
        var blocked = await Assert.ThrowsAsync<JobFailedException>(() => run.RunAsync(stale,
            new Reader(_ => throw new InvalidOperationException("An old consent must not read mail.")), new FakeAIAgent()));
        Assert.Equal("triage_superseded", blocked.ErrorCode);
        Assert.NotNull(blocked.UserMessage);
        Assert.True(await FinishAsync(test, stale, WorkItemStatus.Failed, blocked.UserMessage, blocked.ErrorCode, null, TimeSpan.Zero, default));
        Assert.Null(await run.Queue.RetryAsync(stale.Id, default));
        await run.AssertNotDueAsync();

        await run.SyncAsync(true);
        Assert.NotEqual(stale.Id, (await run.QueueAsync()).Id);
        await run.CompleteAsync(await run.ClaimAsync(), reader, new FakeAIAgent());
        Assert.True(Assert.Single(Assert.Single((await run.Briefs.ReadAsync(alias, default))!.Messages).Actions).Done);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InFlightTriageRequiresTheCurrentDisclosureBeforeDispatchAndPublication(bool dispatched)
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "graph", "mail");
        var run = new Harness(test, alias);
        Assert.True(await run.EnableAsync());
        await run.SyncAsync(true, InboxDatabaseTest.Message("a", "First"));
        await run.QueueAsync();
        var job = await run.ClaimAsync();

        async Task AgeConsentAsync(CancellationToken ct)
        {
            await using var db = await test.Services.GetRequiredService<OwnerContexts>().CreateDbContextAsync(test.OwnerId, ct);
            Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                UPDATE mail.inbox_triage_states SET "ConsentVersion" = 1
                WHERE "OwnerId" = {test.OwnerId} AND "MailboxAlias" = {alias}
                """, ct));
        }

        var reader = new Reader(_ => [Message("a", "Review report")], dispatched ? null : () => AgeConsentAsync(default));
        var agent = dispatched ? new FakeAIAgent((Func<CancellationToken, Task<AgentResponse>>)(async ct =>
        {
            await AgeConsentAsync(ct);
            return new(new ChatMessage(ChatRole.Assistant, NeedsReply));
        })) : new FakeAIAgent();
        var blocked = await Assert.ThrowsAsync<JobFailedException>(() => run.RunAsync(job, reader, agent));

        Assert.Equal("triage_superseded", blocked.ErrorCode);
        Assert.Equal(dispatched ? 1 : 0, agent.Runs.Count);
        Assert.Null(await run.Briefs.ReadAsync(alias, default));
    }

    [PostgresFact]
    public async Task ASuccessfulRetryContinuesTheSweepButANewerSyncMustBeCheckedBeforeItIsFresh()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "graph", "mail");
        var run = new Harness(test, alias);
        Assert.True(await run.EnableAsync());
        await run.SyncAsync(true, Enumerable.Range(0, 9).Select(i => InboxDatabaseTest.Message($"m{i}", "Review report")).ToArray());
        await run.QueueAsync();
        var failed = await run.ClaimAsync();
        Assert.True(await FinishAsync(test, failed, WorkItemStatus.Reconnect, "Reconnect the mailbox.",
            "reconnect", null, TimeSpan.Zero, default));
        Assert.Equal("Reconnect the mailbox.", (await run.StatusAsync()).Error);
        await run.AssertNotDueAsync();

        var retry = Assert.IsType<JobSnapshot>(await run.Queue.RetryAsync(failed.Id, default));
        var claimed = await run.ClaimAsync();
        Assert.Equal(retry.Id, claimed.Id);
        var agent = new FakeAIAgent(Enumerable.Repeat<object>(NeedsReply, 10).ToArray());
        var reader = new Reader(thread => [Message(Assert.Single(thread.Targets).Id, "Review report")]);
        await run.CompleteAsync(claimed, reader, agent);
        Assert.InRange(agent.Runs.Count, 1, 8);
        Assert.Equal((null, null), ((await run.StatusAsync()).Error, (await run.StatusAsync()).LastCompleteAtUtc));

        await run.SyncAsync(false, InboxDatabaseTest.Message("m0", "Changed after the first batch"));
        await run.QueueAsync();
        await run.CompleteAsync(await run.ClaimAsync(), reader, agent);
        Assert.Equal(9, agent.Runs.Count);
        Assert.Null((await run.StatusAsync()).LastCompleteAtUtc);

        await run.QueueAsync();
        await run.CompleteAsync(await run.ClaimAsync(), reader, agent);
        await run.QueueAsync();
        await run.CompleteAsync(await run.ClaimAsync(), reader, agent);
        Assert.Equal(10, agent.Runs.Count);
        Assert.NotNull((await run.StatusAsync()).LastCompleteAtUtc);
    }

    [PostgresFact]
    public async Task LongThreadsAreReducedInChunksAndLateActionsReachTheRightInboxMessage()
    {
        const string tail = "Sign the revised lease on Friday";
        var sent = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "graph", "mail");
        var run = new Harness(test, alias);
        Assert.True(await run.EnableAsync());
        await run.SyncAsync(true, InboxDatabaseTest.Message("reply-provider-id", "Lease") with { ConversationId = "lease" },
            InboxDatabaseTest.Message("inbox-provider-id", "Lease") with { ConversationId = "lease" });
        var reader = new Reader(_ =>
        [
            new("sent-provider-id", sent, "Owner", "Lease", "We started the lease review."),
            new("reply-provider-id", sent.AddHours(1), "Lawyer", "Lease", new string('a', 35_000) + tail),
            new("inbox-provider-id", sent.AddHours(2), "Building manager", "Lease", "For your information: the office is open.")
        ]);
        var replies = Enumerable.Repeat<object>("""{"covered":["p1"],"notes":"Lease background."}""", 8).ToList();
        replies.Add("""{"covered":["p1"],"notes":"m2: Sign the revised lease on Friday."}""");
        replies.Add("""{"covered":["p1"],"notes":"m3: The office is open."}""");
        replies.Add("""{"covered":["p1","p2","p3","p4","p5","p6"],"notes":"The first six parts give the lease background."}""");
        replies.Add("""{"covered":["p1","p2","p3","p4"],"notes":"m2: Sign the revised lease on Friday; m3: office information only."}""");
        replies.Add("""
            {"summary":"Review concluded with a signature request.",
             "messages":[{"id":"m2","category":"needs_you","why":"The lawyer asked you to sign.","actions":["Sign the revised lease on Friday"]},
                         {"id":"m3","category":"fyi","why":"","actions":[]}]}
            """);
        var agent = new FakeAIAgent([.. replies]);
        await run.QueueAsync();

        await run.CompleteAsync(await run.ClaimAsync(), reader, agent);

        var saved = Assert.IsType<InboxBriefing>(await run.Briefs.ReadAsync(alias, default));
        var reply = saved.Messages.Single(m => m.Id == "reply-provider-id");
        Assert.Equal(tail, Assert.Single(reply.Actions).Text);
        var info = saved.Messages.Single(m => m.Id == "inbox-provider-id");
        Assert.Equal(BriefingSection.Fyi, info.Section);
        Assert.Empty(info.Actions);
        var prompts = agent.Runs.Select(sentRun => Assert.Single(sentRun).Text!).ToArray();
        Assert.Contains("We started the lease review.", prompts[0]);
        Assert.Contains(tail, prompts[8]);
        Assert.Contains("the office is open", prompts[9]);
        Assert.Contains(tail, prompts[^2]);
        Assert.Contains(tail, prompts[^1]);
        Assert.All(prompts, prompt => Assert.DoesNotContain("-provider-id", prompt));
    }

    [PostgresFact]
    public async Task AReplyAboutAMessageThatWasNotSentIsRejected()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "graph", "mail");
        var run = new Harness(test, alias);
        Assert.True(await run.EnableAsync());
        await run.SyncAsync(true, InboxDatabaseTest.Message("real", "Report"));
        await run.QueueAsync();
        var agent = new FakeAIAgent("""{"summary":"Summary","messages":[{"id":"m2","category":"fyi","why":"","actions":[]}]}""");

        await run.CompleteAsync(await run.ClaimAsync(), new Reader(_ => [Message("real", "Contents")]), agent);

        // The conversation isn't updated; the sweep records why and publishes nothing for it.
        Assert.Single(agent.Runs);
        Assert.NotNull((await run.StatusAsync()).Error);
        Assert.Empty((await run.Briefs.ReadAsync(alias, default))?.Messages ?? []);
    }

    private static ConversationMessage Message(string id, string body, int minute = 0) =>
        new(id, DateTimeOffset.UnixEpoch.AddMinutes(minute), "", "Report", body);

    // Binds as each account's conversation feature and reads with the account's own token source.
    private sealed class Reader(Func<TriageThread, IReadOnlyList<ConversationMessage>> messages, Func<Task>? afterAuthorize = null)
    {
        public IConversationFeature Bind(IAccountFeatureContext context) => new Feature(messages, afterAuthorize, context);

        private sealed class Feature(Func<TriageThread, IReadOnlyList<ConversationMessage>> messages, Func<Task>? afterAuthorize,
            IAccountFeatureContext context) : IConversationFeature
        {
            public async Task<IReadOnlyList<ConversationMessage>> ReadAsync(TriageThread thread, ProviderRequestCheck authorize,
                CancellationToken ct)
            {
                await authorize(ct);
                Assert.StartsWith("synthetic-access-", await context.Tokens.GetAsync(ct));
                await authorize(ct);
                if (afterAuthorize is not null) await afterAuthorize();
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
        private const string NotDue = "This mailbox no longer needs automatic triage.";
        private Guid Owner => test.OwnerId;
        public IInboxTriage Store => test.Alice.GetRequiredService<IInboxTriage>();
        public IInboxBriefings Briefs => test.Alice.GetRequiredService<IInboxBriefings>();
        public JobQueue Queue => test.Alice.GetRequiredService<JobQueue>();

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

        public async Task AssertNotDueAsync() =>
            Assert.Equal(NotDue, (await Assert.ThrowsAnyAsync<InvalidOperationException>(QueueAsync)).Message);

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
