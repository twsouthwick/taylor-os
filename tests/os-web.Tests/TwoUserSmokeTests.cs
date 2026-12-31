using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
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
        // Arrange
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
        var plans = test.Alice.Mail.CleanupPlans;
        var otherJobs = test.Bob.Jobs;
        var otherPlans = test.Bob.Mail.CleanupPlans;
        await using var worker = await StartWorkerAsync(test);

        // Act
        var classify = await RunAsync(test.Alice, new TabWorkRequest("classify", "mail", "Classify",
            Kind: MailJobKinds.ClassifyMessages, ConnectionAlias: aliceMail));
        var requests = agents.Requests.ToArray();
        var runs = agent.Runs.ToArray();
        var aliceNeedsYou = await GroupAsync(test, alice, aliceMail, InboxGroup.NeedsYou);
        var aliceCleanup = await GroupAsync(test, alice, aliceMail, InboxGroup.SuggestedCleanup);
        var bobCleanup = await GroupAsync(test, bob, bobMail, InboxGroup.SuggestedCleanup);
        var bobLeftAlone = await GroupAsync(test, bob, bobMail, InboxGroup.LeftAlone);

        var guessedJob = await otherJobs.GetByIdAsync(classify.Id);
        var guessedCancel = await otherJobs.CancelAsync(classify.Id);
        var visibleJobs = await otherJobs.GetAllAsync();

        var preview = await RunAsync(test.Alice, new TabWorkRequest("preview", "mail", "Prepare cleanup preview",
            Kind: MailJobKinds.BuildCleanupPreview, ConnectionAlias: aliceMail));
        var plan = await plans.GetLatestAsync(aliceMail, default)
            ?? throw new InvalidOperationException("The synthetic cleanup preview did not save a plan.");
        var guessedPlan = await otherPlans.GetLatestAsync(aliceMail, default);
        var writesAfterPreview = test.Provider.AttemptedWrites.ToArray();

        var otherApproval = await Record.ExceptionAsync(() => otherJobs.QueueAsync(Apply(aliceMail, plan, plan.Digest)));
        var wrongDigest = await Record.ExceptionAsync(() => jobs.QueueAsync(Apply(aliceMail, plan, "not-the-digest")));
        var writesAfterRefusals = test.Provider.AttemptedWrites.ToArray();

        var apply = await RunAsync(test.Alice, Apply(aliceMail, plan, plan.Digest));
        var writesAfterApply = test.Provider.AttemptedWrites.ToArray();
        var remainingNeedsYou = await GroupAsync(test, alice, aliceMail, InboxGroup.NeedsYou);
        var remainingBobMail = await GroupAsync(test, bob, bobMail, InboxGroup.LeftAlone);
        var replay = await jobs.QueueAsync(Apply(aliceMail, plan, plan.Digest));
        var finalBobJobs = await otherJobs.GetAllAsync();

        // Assert
        AssertCompleted(classify);
        Assert.Equal(alice, Assert.Single(requests).OwnerId);
        var prompt = Assert.Single(Assert.Single(runs), message => message.Text.StartsWith("Untrusted mail data", StringComparison.Ordinal)).Text;
        var sent = SentMessages(prompt);
        // Decoded, so escaped characters such as the apostrophe in Bob's subjects can't hide a leak.
        Assert.Equal(["Please review the contract", "Sale ends today", "Weekly newsletter 1", "Weekly newsletter 2"],
            sent.Select(message => message.Subject).Order());
        Assert.Equal(["example.test", "example.test", "partner.example", "shop.example"], sent.Select(message => message.FromDomain).Order());
        Assert.All(sent, message => Assert.DoesNotContain("Bob", message.Subject + message.Body));
        Assert.All(sent, message => Assert.DoesNotContain("Dana", message.FromDomain + message.Subject + message.Body));
        Assert.Equal(["a1"], aliceNeedsYou);
        Assert.Equal(["n1", "n2", "p1"], aliceCleanup);
        Assert.Empty(bobCleanup);
        Assert.Equal(["n1", "p1"], bobLeftAlone);
        Assert.Null(guessedJob);
        Assert.False(guessedCancel);
        Assert.DoesNotContain(visibleJobs, job => job.Id == classify.Id);
        AssertCompleted(preview);
        Assert.IsType<CleanupPlanView>(plan);
        Assert.Equal(CleanupPlanStatus.Prepared, plan.Status);
        Assert.Equal(3, plan.Included);
        Assert.Null(guessedPlan);
        Assert.Empty(writesAfterPreview);
        Assert.IsType<InvalidOperationException>(otherApproval);
        Assert.IsType<InvalidOperationException>(wrongDigest);
        Assert.Empty(writesAfterRefusals);
        AssertCompleted(apply);
        Assert.Equal(
            [("n1", GmailCleanupDestination.Archive), ("n2", GmailCleanupDestination.Archive), ("p1", GmailCleanupDestination.Trash)],
            writesAfterApply.Select(move => (move.MessageId, move.Destination)).Order());
        Assert.All(writesAfterApply, move => Assert.Equal(test.Mailbox(alice, aliceMail), move.Mailbox));
        Assert.Equal(["a1"], remainingNeedsYou);
        Assert.Equal(["n1", "p1"], remainingBobMail);
        Assert.Equal(apply.Id, replay.Id);
        Assert.Equal(3, test.Provider.AttemptedWrites.Count);
        Assert.Equal([MailJobKinds.SyncInbox], finalBobJobs.Select(job => job.Kind));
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

    // Each wait takes the owner's job change token before reading, so a finish between the read and the wait still wakes it.
    private static async Task<WorkItemProgress> RunAsync(ITayOsUser user, TabWorkRequest request)
    {
        var jobs = user.Jobs;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var job = await jobs.QueueAsync(request, timeout.Token);
        while (true)
        {
            var changed = user.Changes.Watch(ChangeTopic.Jobs);
            var latest = await jobs.GetByIdAsync(job.Id, timeout.Token);
            if (latest is { IsTerminal: true })
            {
                return latest;
            }
            await ChangedAsync(changed, timeout.Token);
        }
    }

    private static async Task ChangedAsync(IChangeToken token, CancellationToken ct)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.RegisterChangeCallback(state => ((TaskCompletionSource)state!).TrySetResult(), changed);
        if (token.HasChanged)
            changed.TrySetResult();
        await changed.Task.WaitAsync(ct);
    }

    private static async Task<List<string>> GroupAsync(InboxDatabaseTest test, Guid owner, string alias, InboxGroup group) =>
        [.. (await test.For(owner).Mail.Inbox.GetOverviewAsync(new InboxQuery(Mailbox: alias), default)).Group(group).Messages
            .Select(message => message.MessageId).Order()];

    // The host's job worker, polling often; Copilot is the scripted agent.
    private static void WorkerServices(IServiceCollection services, IAgentFactory agents)
    {
        services.Configure<JobRunnerOptions>(options => options.PollInterval = TimeSpan.FromMilliseconds(20));
        services.AddSingleton(agents);
    }

    private static async Task<RunningWorker> StartWorkerAsync(InboxDatabaseTest test)
    {
        var worker = test.Services.GetServices<IHostedService>().OfType<JobWorker>().Single();
        await worker.StartAsync(default);
        return new(worker);
    }

    private sealed class RunningWorker(JobWorker worker) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => new(worker.StopAsync(default));
    }
}
