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
    public async Task BackfillResumesAfterLeaseExpiryAndUnchangedThreadsDoNotUseInference()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, "google", "mail");
        var (otherAlias, _) = await test.ConnectAsync(test.OtherOwnerId, "google", "mail");
        var run = new Harness(test, alias);
        await Assert.ThrowsAsync<InboxTriageNotDueException>(() => run.QueueAsync());
        Assert.False(await run.Store.SetConsentAsync(otherAlias, Guid.NewGuid(), true, default));
        Assert.True(await run.EnableAsync());
        Assert.True((await run.StatusAsync()).WaitingForSync);
        await run.SyncAsync(true, InboxDatabaseTest.Message("a", "First"),
            InboxDatabaseTest.Message("b", "Second") with { ConversationId = "t" },
            InboxDatabaseTest.Message("c", "Third") with { ConversationId = "t" });
        Assert.Equal((test.OwnerId, alias), Assert.Single(await run.ListPendingTriageAsync()));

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
        Assert.Empty((await test.Bob.GetRequiredService<InboxBriefingStore>().ReadAsync( alias, default))?.Messages ?? []);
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

        await using (var db = await test.Services.GetRequiredService<OwnerDatabase>().CreateDbContextAsync(test.OwnerId))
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
        Assert.Empty(await run.ListPendingTriageAsync());
        var saved = Assert.IsType<InboxBriefing>(await run.Briefs.ReadAsync(alias, default));
        Assert.True(saved.Messages.Single(m => m.Id == "a").Actions[0].Done);
        Assert.Equal(BriefingSection.Fyi, saved.Messages.Single(m => m.Id == "b").Section);
        Assert.Equal(BriefingSection.Junk, saved.Messages.Single(m => m.Id == "c").Section);
        Assert.DoesNotContain((await test.Inbox.GetTodayAsync(default)).NeedsYou.Messages, m => m.MessageId == "b");
        Assert.Null(await test.Inbox.DismissAsync(alias, "b", saved.Messages.Single(m => m.Id == "b").ContentVersion,
            InboxDisposition.NotForMe, default));
        Assert.Equal(BriefingSection.Fyi, (await run.Briefs.ReadInputsAsync(alias, 10, default))!.Messages.Single(m => m.Id == "b").Section);
        var digest = Assert.IsType<InboxDigestSummary>(await run.Briefs.ReadDigestAsync(alias, default));
        Assert.Equal((true, 3), (digest.Automatic, digest.Total));
        var page = Assert.IsType<InboxBriefing>(await run.Briefs.ReadAutomaticPageAsync(alias, 1, 1, default));
        Assert.Equal("b", Assert.Single(page.Messages).Id);

        await run.SyncAsync(false);
        await run.QueueAsync();
        await run.CompleteAsync(await run.ClaimAsync(), reader, agent);
        Assert.Equal(2, agent.Runs.Count);

        archivedText = "Only this out-of-Inbox message changed.";
        var newReader = new Reader(thread => thread.ConversationId is null ? throw InboxConversationReader.Incomplete()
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
        var accounts = test.Services.GetRequiredService<ConnectedAccountStore>();
        var grant = (await accounts.GetGrantAsync(test.OwnerId, alias, default))!;
        Assert.Equal("reconnected", await accounts.SaveAsync(test.OwnerId, "graph", new(alias, grant.Revision),
            new("mail", "mail"), grant.Tokens, default));
        var superseded = await Assert.ThrowsAsync<JobFailedException>(() => run.RunAsync(queuedBeforeReconnect, validReader, agent));
        Assert.Equal("triage_superseded", superseded.ErrorCode);
        Assert.False((await run.StatusAsync()).Enabled);
        Assert.Empty(agent.Runs);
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
        Assert.Empty(await run.ListPendingTriageAsync());

        var retry = Assert.IsType<JobSnapshot>(await run.Queue.RetryAsync(failed.Id, default));
        var claimed = await run.ClaimAsync();
        Assert.Equal(retry.Id, claimed.Id);
        var agent = new FakeAIAgent(Enumerable.Repeat<object>(NeedsReply, 10).ToArray());
        var reader = new Reader(thread => [Message(Assert.Single(thread.Targets).Id, "Review report")]);
        await run.CompleteAsync(claimed, reader, agent);
        Assert.InRange(agent.Runs.Count, 1, 8);
        Assert.Null((await run.StatusAsync()).Error);
        Assert.Equal((test.OwnerId, alias), Assert.Single(await run.ListPendingTriageAsync()));

        await run.SyncAsync(false, InboxDatabaseTest.Message("m0", "Changed after the first batch"));
        await run.QueueAsync();
        await run.CompleteAsync(await run.ClaimAsync(), reader, agent);
        Assert.Equal(9, agent.Runs.Count);
        Assert.Null((await run.StatusAsync()).LastCompleteAtUtc);
        Assert.Equal((test.OwnerId, alias), Assert.Single(await run.ListPendingTriageAsync()));

        await run.QueueAsync();
        await run.CompleteAsync(await run.ClaimAsync(), reader, agent);
        await run.QueueAsync();
        await run.CompleteAsync(await run.ClaimAsync(), reader, agent);
        Assert.Equal(10, agent.Runs.Count);
        Assert.NotNull((await run.StatusAsync()).LastCompleteAtUtc);
    }

    private static ConversationMessage Message(string id, string body, int minute = 0) =>
        new(id, DateTimeOffset.UnixEpoch.AddMinutes(minute), "", "Report", body);

    // Binds as each account's conversation feature and reads with the account's own token source.
    private sealed class Reader(Func<TriageThread, IReadOnlyList<ConversationMessage>> messages, Func<Task>? afterAuthorize = null)
    {
        public IConversationFeature Bind(AccountBinding binding) => new Feature(messages, afterAuthorize, binding);

        private sealed class Feature(Func<TriageThread, IReadOnlyList<ConversationMessage>> messages, Func<Task>? afterAuthorize,
            AccountBinding binding) : IConversationFeature
        {
            public async Task<IReadOnlyList<ConversationMessage>> ReadAsync(TriageThread thread, Func<CancellationToken, Task> authorize,
                CancellationToken ct)
            {
                await authorize(ct);
                Assert.StartsWith("synthetic-access-", await binding.Tokens.GetAsync(ct));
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
        private Guid Owner => test.OwnerId;
        private ConnectedAccountStore Accounts => test.Services.GetRequiredService<ConnectedAccountStore>();
        public InboxTriageStore Store => test.Alice.GetRequiredService<InboxTriageStore>();
        public InboxBriefingStore Briefs => test.Alice.GetRequiredService<InboxBriefingStore>();
        public PostgresJobQueue Queue => test.Alice.GetRequiredService<PostgresJobQueue>();

        public async Task<InboxTriageStatus> StatusAsync() => Assert.IsType<InboxTriageStatus>(await Store.StatusAsync(alias, default));
        public async Task<bool> EnableAsync() => await Store.SetConsentAsync(alias, (await StatusAsync()).GrantRevision, true, default);

        public async Task SyncAsync(bool snapshot, params InboxMessage[] messages)
        {
            var grant = (await Accounts.GetGrantAsync(Owner, alias, default))!;
            var (consent, needsSnapshot) = await Store.SyncConsentAsync(alias, grant.Revision, default);
            Assert.Equal(snapshot, needsSnapshot);
            var batch = new InboxSyncBatch(messages, [], snapshot, "synthetic-cursor", false) { TriageConsentId = consent };
            Assert.Equal(InboxWriteResult.Saved,
                (await test.WithSyntheticLeaseAsync(Owner, alias, fence => test.Inbox.ApplyAsync(alias, batch, fence, default))).Result);
        }

        public Task<JobSnapshot> QueueAsync() => Queue.EnqueueAsync(new(Guid.NewGuid().ToString("N"), "mail", "Automatic Inbox triage", Kind: JobKind.TriageInbox, ConnectionAlias: alias), true, default);
        public async Task<JobSnapshot> ClaimAsync()
        {
            await using var scope = await test.Services.GetRequiredService<IServiceScopeFactory>().CreateSystemScopeAsync();
            return Assert.IsType<JobSnapshot>(await scope.ServiceProvider.GetRequiredService<IJobClaimStore>().ClaimAsync(default));
        }

        public async Task<IReadOnlyList<(Guid OwnerId, string Alias)>> ListPendingTriageAsync()
        {
            await using var scope = await test.Services.GetRequiredService<IServiceScopeFactory>().CreateSystemScopeAsync();
            return [.. (await scope.ServiceProvider.GetRequiredService<IInboxSyncScheduleStore>().ListPendingTriageAsync(default))
                .Select(candidate => (candidate.User.Id, candidate.Alias))];
        }

        public async Task<JobOutcome> RunAsync(JobSnapshot job, Reader reader, FakeAIAgent agent)
        {
            await using var system = await test.Services.GetRequiredService<IServiceScopeFactory>().CreateSystemScopeAsync();
            var inference = new InboxTriageInference(new FakeAgentFactory(agent), Options.Create(new CopilotOptions()), TimeProvider.System);
            var binder = TestAccountResolver.Create(Accounts, (binding, features) => features.Set(reader.Bind(binding)));
            var handler = new InboxTriageJob(Store, inference, Accounts, binder, TimeProvider.System);
            return await handler.RunAsync(JsonSerializer.Deserialize<DashboardJobPayload>(job.Payload)!,
                new(job, system.ServiceProvider.GetRequiredService<IJobLeaseStore>()), default);
        }

        public async Task CompleteAsync(JobSnapshot job, Reader reader, FakeAIAgent agent)
        {
            var outcome = await RunAsync(job, reader, agent);
            Assert.True(await FinishAsync(test, job, WorkItemStatus.Completed, outcome.Message, null, outcome.Result, TimeSpan.Zero, default));
        }
    }
}
