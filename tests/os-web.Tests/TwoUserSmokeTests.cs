using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Fakes;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

/// <summary>
/// The hosted rollout smoke path (#59): two signed-in owners with synthetic Gmail connections run Copilot
/// classification, a cleanup preview and a confirmed apply through the real job worker, queue and stores on
/// PostgreSQL. Copilot is a scripted <see cref="FakeAIAgent"/> and the only provider write goes to a recording fake.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class TwoUserSmokeTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task TwoOwnersStayIsolatedThroughTypedCopilotOutputAndConfirmedCleanup()
    {
        FakeAIAgent agent = null!;
        agent = new FakeAIAgent((Func<CancellationToken, Task<AgentResponse>>)(_ => Task.FromResult(Classify(agent.Runs[^1]))));
        var agents = new FakeAgentFactory(agent);
        await using var test = await InboxDatabaseTest.CreateAsync(postgres, services => WorkerServices(services, agents));
        var alice = test.OwnerId;
        var bob = test.OtherOwnerId;
        var (aliceMail, _) = await test.ConnectAsync(alice, ConnectedAccountProviders.Google, "alice-gmail", cleanup: true);
        var (bobMail, _) = await test.ConnectAsync(bob, ConnectedAccountProviders.Google, "bob-gmail", cleanup: true);
        // Both owners use the same provider message ids, so any cross-owner lookup would collide.
        await test.SeedAsync(alice, aliceMail,
            InboxDatabaseTest.Message("a1", "Please review the contract") with { Sender = "Dana <dana@partner.example>" },
            InboxDatabaseTest.Message("n1", "Weekly newsletter 1") with { Sender = "News <news@example.test>" },
            InboxDatabaseTest.Message("n2", "Weekly newsletter 2") with { Sender = "News <news@example.test>" },
            InboxDatabaseTest.Message("p1", "Sale ends today") with { Sender = "Shop <deals@shop.example>" });
        await test.SeedAsync(bob, bobMail,
            InboxDatabaseTest.Message("n1", "Bob's private newsletter") with { Sender = "News <news@example.test>" },
            InboxDatabaseTest.Message("p1", "Bob's private sale") with { Sender = "Shop <deals@shop.example>" });

        var jobs = test.Orchestrator;
        var plans = test.Alice.GetRequiredService<ITayOsUser>().Mail.CleanupPlans;
        var worker = Worker(test);
        await worker.StartAsync(default);
        try
        {
            // Typed Copilot output is validated and saved for the job's owner only.
            var classify = await RunAsync(jobs, new TabWorkRequest("classify", "mail", "Classify",
                Kind: MailJobKinds.ClassifyMessages, ConnectionAlias: aliceMail));
            AssertCompleted(classify);
            Assert.Equal(alice, Assert.Single(agents.Requests).OwnerId);
            var prompt = Assert.Single(Assert.Single(agent.Runs), message => message.Text.StartsWith("Untrusted mail data", StringComparison.Ordinal)).Text;
            var sent = SentMessages(prompt);
            // Decoded, so escaped characters such as the apostrophe in Bob's subjects can't hide a leak.
            Assert.Equal(["Please review the contract", "Sale ends today", "Weekly newsletter 1", "Weekly newsletter 2"],
                sent.Select(message => message.Subject).Order());
            Assert.Equal(["example.test", "example.test", "partner.example", "shop.example"], sent.Select(message => message.FromDomain).Order());
            Assert.All(sent, message => Assert.DoesNotContain("Bob", message.Subject + message.Body));
            Assert.All(sent, message => Assert.DoesNotContain("Dana", message.FromDomain + message.Subject + message.Body));
            Assert.Equal(["a1"], await GroupAsync(test, alice, aliceMail, InboxGroup.NeedsYou));
            Assert.Equal(["n1", "n2", "p1"], await GroupAsync(test, alice, aliceMail, InboxGroup.SuggestedCleanup));
            Assert.Empty(await GroupAsync(test, bob, bobMail, InboxGroup.SuggestedCleanup));
            Assert.Equal(["n1", "p1"], await GroupAsync(test, bob, bobMail, InboxGroup.LeftAlone));

            var otherJobs = test.Bob.GetRequiredService<ITayOsUser>().Jobs;
            var otherPlans = test.Bob.GetRequiredService<ITayOsUser>().Mail.CleanupPlans;
            // A guessed job id is invisible to the other owner.
            Assert.Null(await otherJobs.GetByIdAsync(classify.Id));
            Assert.False(await otherJobs.CancelAsync(classify.Id));
            Assert.DoesNotContain(await otherJobs.GetAllAsync(), job => job.Id == classify.Id);

            // A preview reads only local state and never writes to the provider.
            var preview = await RunAsync(jobs, new TabWorkRequest("preview", "mail", "Prepare cleanup preview",
                Kind: MailJobKinds.BuildCleanupPreview, ConnectionAlias: aliceMail));
            AssertCompleted(preview);
            var plan = Assert.IsType<CleanupPlanView>(await plans.GetLatestAsync(aliceMail, default));
            Assert.Equal(CleanupPlanStatus.Prepared, plan.Status);
            Assert.Equal(3, plan.Included);
            Assert.Null(await otherPlans.GetLatestAsync(aliceMail, default));
            Assert.Empty(test.Provider.AttemptedWrites);

            // Only the owner can confirm, and only the exact preview they saw.
            await Assert.ThrowsAsync<InvalidOperationException>(() => otherJobs.QueueAsync(Apply(aliceMail, plan, plan.Digest)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => jobs.QueueAsync(Apply(aliceMail, plan, "not-the-digest")));
            Assert.Empty(test.Provider.AttemptedWrites);

            var apply = await RunAsync(jobs, Apply(aliceMail, plan, plan.Digest));
            AssertCompleted(apply);
            Assert.Equal(
                [("n1", GmailCleanupDestination.Archive), ("n2", GmailCleanupDestination.Archive), ("p1", GmailCleanupDestination.Trash)],
                test.Provider.AttemptedWrites.Select(move => (move.MessageId, move.Destination)).Order());
            Assert.All(test.Provider.AttemptedWrites, move => Assert.Equal(test.Mailbox(alice, aliceMail), move.Mailbox));
            Assert.Equal(["a1"], await GroupAsync(test, alice, aliceMail, InboxGroup.NeedsYou));
            Assert.Equal(["n1", "p1"], await GroupAsync(test, bob, bobMail, InboxGroup.LeftAlone));

            // Confirming again returns the finished job; nothing moves twice.
            var replay = await jobs.QueueAsync(Apply(aliceMail, plan, plan.Digest));
            Assert.Equal(apply.Id, replay.Id);
            Assert.Equal(3, test.Provider.AttemptedWrites.Count);
            // Bob sees only his own Inbox sync.
            Assert.Equal([MailJobKinds.SyncInbox], (await otherJobs.GetAllAsync()).Select(job => job.Kind));
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [PostgresFact]
    public async Task AConfirmedCleanupStopsBeforeAnyWriteWhenTheAccountCantMoveMail()
    {
        FakeAIAgent agent = null!;
        agent = new FakeAIAgent((Func<CancellationToken, Task<AgentResponse>>)(_ => Task.FromResult(Classify(agent.Runs[^1]))));
        await using var test = await InboxDatabaseTest.CreateAsync(postgres, services => WorkerServices(services, new FakeAgentFactory(agent)));
        var alice = test.OwnerId;
        var (aliceMail, _) = await test.ConnectAsync(alice, ConnectedAccountProviders.Google, "alice-gmail", cleanup: true);
        await test.SeedAsync(alice, aliceMail,
            InboxDatabaseTest.Message("n1", "Weekly newsletter 1") with { Sender = "News <news@example.test>" },
            InboxDatabaseTest.Message("n2", "Weekly newsletter 2") with { Sender = "News <news@example.test>" });
        // Cleanup is enabled, but the provider binds no move feature for the account.
        test.Provider.BindsMoves = false;
        var jobs = test.Orchestrator;
        var plans = test.Alice.GetRequiredService<ITayOsUser>().Mail.CleanupPlans;
        var worker = Worker(test);
        await worker.StartAsync(default);
        try
        {
            AssertCompleted(await RunAsync(jobs, new TabWorkRequest("classify", "mail", "Classify",
                Kind: MailJobKinds.ClassifyMessages, ConnectionAlias: aliceMail)));
            AssertCompleted(await RunAsync(jobs, new TabWorkRequest("preview", "mail", "Prepare cleanup preview",
                Kind: MailJobKinds.BuildCleanupPreview, ConnectionAlias: aliceMail)));
            var plan = Assert.IsType<CleanupPlanView>(await plans.GetLatestAsync(aliceMail, default));
            Assert.Equal(2, plan.Included);

            var apply = await RunAsync(jobs, Apply(aliceMail, plan, plan.Digest));

            Assert.Contains("Reconnect the account and enable cleanup again", apply.Message, StringComparison.Ordinal);
            Assert.Empty(test.Provider.AttemptedWrites);
            var finished = Assert.IsType<CleanupPlanView>(await plans.GetAsync(plan.Id, default));
            Assert.All(finished.Groups.Where(g => !g.Excluded), g => Assert.Equal((0, 0), (g.Moved, g.Unknown)));
            Assert.Equal(["n1", "n2"], await GroupAsync(test, alice, aliceMail, InboxGroup.SuggestedCleanup));
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    private static void AssertCompleted(WorkItemProgress job) =>
        Assert.True(job.Status == WorkItemStatus.Completed, $"{job.Title}: {job.Status}: {job.Message}");

    private static TabWorkRequest Apply(string alias, CleanupPlanView plan, string digest) =>
        new($"apply:{plan.Id:N}", "mail", "Apply cleanup", Kind: MailJobKinds.ApplyCleanupPlan, ConnectionAlias: alias,
            PreviewJobId: plan.Id, ConfirmationDigest: digest);

    /// <summary>Answers a classification prompt with one typed entry per sent id, as a well-behaved model would.</summary>
    private static AgentResponse Classify(IReadOnlyList<ChatMessage> messages)
    {
        var prompt = messages.Select(message => message.Text).Single(text => text.StartsWith("Untrusted mail data", StringComparison.Ordinal));
        var classifications = SentMessages(prompt).Select(message =>
        {
            var (category, suggestion) = message.Subject.Contains("review", StringComparison.OrdinalIgnoreCase) ? ("take_action", "keep")
                : message.Subject.Contains("Sale", StringComparison.Ordinal) ? ("none", "delete")
                : ("none", "archive");
            return new { id = message.Id, category, suggestion, reason = "Synthetic." };
        });
        return new AgentResponse(new ChatMessage(ChatRole.Assistant, JsonSerializer.Serialize(new { classifications })));
    }

    private sealed record SentMessage(string Id, string FromDomain, string Subject, string Body);

    private static List<SentMessage> SentMessages(string prompt)
    {
        using var input = JsonDocument.Parse(prompt[(prompt.IndexOf('\n') + 1)..]);
        return [.. input.RootElement.EnumerateArray().Select(message => new SentMessage(
            message.GetProperty("id").GetString()!, message.GetProperty("fromDomain").GetString()!,
            message.GetProperty("subject").GetString()!, message.GetProperty("body").GetString()!))];
    }

    private static async Task<WorkItemProgress> RunAsync(IAgentOrchestratorService jobs, TabWorkRequest request)
    {
        var job = await jobs.QueueAsync(request);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var latest = await jobs.GetByIdAsync(job.Id);
            if (latest is { IsTerminal: true })
            {
                return latest;
            }
            await Task.Delay(40, timeout.Token);
        }
    }

    private static async Task<List<string>> GroupAsync(InboxDatabaseTest test, Guid owner, string alias, InboxGroup group) =>
        [.. (await test.For(owner).GetRequiredService<ITayOsUser>().Mail.Inbox.GetOverviewAsync(new InboxQuery(Mailbox: alias), default)).Group(group).Messages
            .Select(message => message.MessageId).Order()];

    // The host's job worker, polling often; Copilot is the scripted agent.
    private static void WorkerServices(IServiceCollection services, IAgentFactory agents)
    {
        services.Configure<JobRunnerOptions>(options => options.PollInterval = TimeSpan.FromMilliseconds(20));
        services.AddSingleton(agents);
    }

    private static JobWorker Worker(InboxDatabaseTest test) =>
        test.Services.GetServices<IHostedService>().OfType<JobWorker>().Single();
}
