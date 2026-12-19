using System.Net;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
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
    [PostgresTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TwoOwnersStayIsolatedThroughTypedCopilotOutputAndConfirmedCleanup(bool approveUnsubscribe, bool cancelDuringUnsubscribe)
    {
        var endpoint = new Uri("https://lists.example.test/u/alice-synthetic?code=private");
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var alice = test.OwnerId;
        var bob = test.OtherOwnerId;
        var (aliceMail, _) = await test.ConnectAsync(alice, ConnectedAccountSettings.Google, "alice-gmail", cleanup: true);
        var (bobMail, _) = await test.ConnectAsync(bob, ConnectedAccountSettings.Google, "bob-gmail", cleanup: true);
        // Both owners use the same provider message ids, so any cross-owner lookup would collide.
        await test.SeedAsync(alice, aliceMail,
            InboxDatabaseTest.Message("a1", "Please review the contract") with { Sender = "Dana <dana@partner.example>" },
            InboxDatabaseTest.Message("n1", "Weekly newsletter 1") with { Sender = "News <news@example.test>" },
            InboxDatabaseTest.Message("n2", "Weekly newsletter 2") with { Sender = "News <news@example.test>" },
            InboxDatabaseTest.Message("p1", "Sale ends today") with
            {
                Sender = "Shop <deals@shop.example>", OneClickUnsubscribeEndpoint = endpoint
            },
            InboxDatabaseTest.Message("p2", "Sale ends today") with { Sender = "Shop <deals@shop.example>" });
        await test.SeedAsync(bob, bobMail,
            InboxDatabaseTest.Message("n1", "Bob's private newsletter") with { Sender = "News <news@example.test>" },
            InboxDatabaseTest.Message("p1", "Bob's private sale") with
            {
                Sender = "Shop <deals@shop.example>", OneClickUnsubscribeEndpoint = new("https://lists.example.test/u/bob-synthetic")
            });

        FakeAIAgent agent = null!;
        agent = new FakeAIAgent((Func<CancellationToken, Task<AgentResponse>>)(_ => Task.FromResult(Classify(agent.Runs[^1]))));
        var agents = new FakeAgentFactory(agent);
        var writer = new RecordingCleanupWriter();
        var transport = new RecordingUnsubscribeTransport(cancelDuringUnsubscribe);
        await using var services = WorkerServices(test, agents, writer, transport);
        var jobs = services.GetRequiredService<IAgentOrchestratorService>();
        var plans = services.GetRequiredService<CleanupPlanStore>();
        var worker = services.GetRequiredService<JobWorker>();
        await worker.StartAsync(default);
        try
        {
            // Typed Copilot output is validated and saved for the job's owner only.
            var classify = await RunAsync(jobs, alice, new TabWorkRequest("classify", "mail", "Classify",
                Kind: JobKind.ClassifyMessages, ConnectionAlias: aliceMail));
            AssertCompleted(classify);
            Assert.Equal(alice, Assert.Single(agents.Requests).OwnerId);
            var prompt = Assert.Single(Assert.Single(agent.Runs), message => message.Text.StartsWith("Untrusted mail data", StringComparison.Ordinal)).Text;
            var sent = SentMessages(prompt);
            // Decoded, so escaped characters such as the apostrophe in Bob's subjects can't hide a leak.
            Assert.Equal(["Please review the contract", "Sale ends today", "Sale ends today", "Weekly newsletter 1", "Weekly newsletter 2"],
                sent.Select(message => message.Subject).Order());
            Assert.Equal(["example.test", "example.test", "partner.example", "shop.example", "shop.example"], sent.Select(message => message.FromDomain).Order());
            Assert.All(sent, message => Assert.DoesNotContain("Bob", message.Subject + message.Body));
            Assert.All(sent, message => Assert.DoesNotContain("Dana", message.FromDomain + message.Subject + message.Body));
            Assert.Equal(["a1"], await GroupAsync(test, alice, aliceMail, InboxGroup.NeedsYou));
            Assert.Equal(["n1", "n2", "p1", "p2"], await GroupAsync(test, alice, aliceMail, InboxGroup.SuggestedCleanup));
            Assert.Empty(await GroupAsync(test, bob, bobMail, InboxGroup.SuggestedCleanup));
            Assert.Equal(["n1", "p1"], await GroupAsync(test, bob, bobMail, InboxGroup.LeftAlone));

            // A guessed job id is invisible to the other owner.
            Assert.Null(await jobs.GetByIdAsync(bob, classify.Id));
            Assert.False(await jobs.CancelAsync(bob, classify.Id));
            Assert.DoesNotContain(await jobs.GetAllAsync(bob), job => job.Id == classify.Id);

            // A preview reads only local state and never writes to the provider.
            var preview = await RunAsync(jobs, alice, new TabWorkRequest("preview", "mail", "Prepare cleanup preview",
                Kind: JobKind.BuildCleanupPreview, ConnectionAlias: aliceMail));
            AssertCompleted(preview);
            var plan = Assert.IsType<CleanupPlanView>(await plans.GetLatestAsync(alice, aliceMail, default));
            Assert.Equal(CleanupPlanStatus.Prepared, plan.Status);
            Assert.Equal(4, plan.Included);
            Assert.Null(await plans.GetLatestAsync(bob, aliceMail, default));
            Assert.Empty(writer.Moves);
            Assert.Empty(transport.Targets);
            var group = Assert.Single(plan.Groups, g => g.DestinationId == CleanupGrouping.GmailTrash);
            Assert.Equal((2, 1, 0), (group.Count, group.Unsubscribe!.Available, group.Unsubscribe.Selected));

            // Only the owner can confirm, and only the exact preview they saw.
            Assert.Null(await plans.SetUnsubscribeSelectedAsync(bob, aliceMail, plan.Id, group.Key, true, default));
            Assert.Null(await plans.SetUnsubscribeSelectedAsync(alice, bobMail, plan.Id, group.Key, true, default));
            await Assert.ThrowsAsync<InvalidOperationException>(() => jobs.QueueAsync(bob, Apply(aliceMail, plan, plan.Digest)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => jobs.QueueAsync(alice, Apply(aliceMail, plan, "not-the-digest")));
            Assert.Empty(writer.Moves);

            if (approveUnsubscribe)
            {
                var selected = Assert.IsType<CleanupPlanView>(
                    await plans.SetUnsubscribeSelectedAsync(alice, aliceMail, plan.Id, group.Key, true, default));
                Assert.NotEqual(plan.Digest, selected.Digest);
                await Assert.ThrowsAsync<InvalidOperationException>(() => jobs.QueueAsync(alice, Apply(aliceMail, selected, plan.Digest)));
                plan = selected;
            }
            Assert.Empty(transport.Targets);

            var queuedApply = await jobs.QueueAsync(alice, Apply(aliceMail, plan, plan.Digest));
            if (cancelDuringUnsubscribe)
            {
                try
                {
                    await transport.RequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    var inFlight = Assert.IsType<WorkItemProgress>(await jobs.GetByIdAsync(alice, queuedApply.Id));
                    Assert.Contains("1 unknown", UnsubscribeActivity(inFlight).Value);
                    Assert.True(await jobs.CancelAsync(alice, queuedApply.Id));
                }
                finally
                {
                    transport.ReleaseResponse.TrySetResult();
                }
                var cancelled = await WaitForCompletionAsync(jobs, alice, queuedApply.Id);
                Assert.Equal(WorkItemStatus.Cancelled, cancelled.Status);
                Assert.Contains("1 succeeded", UnsubscribeActivity(cancelled).Value);
                Assert.Equal(endpoint, Assert.Single(transport.Targets));
                Assert.DoesNotContain(writer.Moves, move => move.MessageId == "p1");
                return;
            }

            var apply = await WaitForCompletionAsync(jobs, alice, queuedApply.Id);
            AssertCompleted(apply);
            Assert.Equal(
                [("n1", CleanupGrouping.GmailArchive), ("n2", CleanupGrouping.GmailArchive), ("p1", CleanupGrouping.GmailTrash),
                    ("p2", CleanupGrouping.GmailTrash)],
                writer.Moves.Select(move => (move.MessageId, move.DestinationId)).Order());
            Assert.All(writer.Moves, move => Assert.Equal((ConnectedAccountSettings.Google, "synthetic-access-alice-gmail"),
                (move.Provider, move.AccessToken)));
            Assert.Equal(["a1"], await GroupAsync(test, alice, aliceMail, InboxGroup.NeedsYou));
            Assert.Equal(["n1", "p1"], await GroupAsync(test, bob, bobMail, InboxGroup.LeftAlone));
            Assert.Equal(approveUnsubscribe ? [endpoint] : Array.Empty<Uri>(), transport.Targets);
            if (approveUnsubscribe)
            {
                Assert.Contains("1 succeeded", UnsubscribeActivity(apply).Value);
            }

            // Confirming again returns the finished job; nothing moves twice.
            var replay = await jobs.QueueAsync(alice, Apply(aliceMail, plan, plan.Digest));
            Assert.Equal(apply.Id, replay.Id);
            Assert.Equal(4, writer.Moves.Count);
            Assert.Equal(approveUnsubscribe ? 1 : 0, transport.Targets.Count);
            Assert.Empty(await jobs.GetAllAsync(bob));
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    private static void AssertCompleted(WorkItemProgress job) =>
        Assert.True(job.Status == WorkItemStatus.Completed, $"{job.Title}: {job.Status}: {job.Message}");

    private static TabSummary UnsubscribeActivity(WorkItemProgress job)
    {
        var activity = Assert.Single(job.Summaries, s => s.Title == "One-click unsubscribe");
        var json = JsonSerializer.Serialize(activity);
        Assert.DoesNotContain("Sale ends today", json);
        Assert.DoesNotContain("alice-synthetic", json);
        Assert.DoesNotContain("code=private", json);
        Assert.DoesNotContain("https://", json);
        return activity;
    }

    private static TabWorkRequest Apply(string alias, CleanupPlanView plan, string digest) =>
        new($"apply:{plan.Id:N}", "mail", "Apply cleanup", Kind: JobKind.ApplyCleanupPlan, ConnectionAlias: alias,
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

    private static async Task<WorkItemProgress> RunAsync(IAgentOrchestratorService jobs, Guid owner, TabWorkRequest request)
    {
        var job = await jobs.QueueAsync(owner, request);
        return await WaitForCompletionAsync(jobs, owner, job.Id);
    }

    private static async Task<WorkItemProgress> WaitForCompletionAsync(IAgentOrchestratorService jobs, Guid owner, string jobId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var latest = await jobs.GetByIdAsync(owner, jobId);
            if (latest is { IsTerminal: true })
            {
                return latest;
            }
            await Task.Delay(40, timeout.Token);
        }
    }

    private static async Task<List<string>> GroupAsync(InboxDatabaseTest test, Guid owner, string alias, InboxGroup group) =>
        [.. (await test.Inbox.GetOverviewAsync(owner, new InboxQuery(Mailbox: alias), default)).Group(group).Messages
            .Select(message => message.MessageId).Order()];

    private static ServiceProvider WorkerServices(InboxDatabaseTest test, IAgentFactory agents, IMailboxCleanupWriter writer,
        HttpMessageHandler unsubscribeTransport)
    {
        var services = new ServiceCollection();
        NewsRefreshTests.AddQueueServices(services, test.Factory);
        // Share the fixture's key ring and stores, so the worker reads the tokens and Inbox the fixture saved.
        services.AddSingleton(test.Services.GetRequiredService<IDataProtectionProvider>());
        services.AddSingleton(test.Services.GetRequiredService<ProtectedCache>());
        services.Configure<JobRunnerOptions>(options => options.PollInterval = TimeSpan.FromMilliseconds(20));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(test.Services.GetRequiredService<ConnectedAccountStore>());
        services.AddSingleton<IConnectedAccountStore>(provider => provider.GetRequiredService<ConnectedAccountStore>());
        services.AddSingleton(new ConnectedAccountSettings(name => name switch
        {
            "GOOGLE_CLIENT_ID" => InboxDatabaseTest.GoogleClientId,
            "GOOGLE_CLIENT_SECRET" => "synthetic-secret",
            "TAYOS_CONNECTED_ACCOUNTS_ORIGIN" => "https://dashboard.example.test",
            _ => null
        }));
        // Tokens are valid for an hour, so no refresh is expected; a call would fail the apply.
        services.AddSingleton(Substitute.For<IDelegatedTokenRefresher>());
        services.AddHttpClient();
        services.AddSingleton(test.Inbox);
        services.AddSingleton<IMailContentSource>(provider => provider.GetRequiredService<InboxStore>());
        services.AddSingleton<IMailClassificationStore>(provider => provider.GetRequiredService<InboxStore>());
        services.AddSingleton(agents);
        // Copilot options bind from configuration; an empty one keeps the defaults and no token.
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddTayOsCopilotJobs();
        services.AddSingleton<CleanupPlanStore>();
        services.AddSingleton(writer);
        services.AddSingleton<IUnsubscribeSender>(_ => new UnsubscribeSender(new HttpClient(unsubscribeTransport)));
        services.AddScoped<BuildCleanupPreviewJobHandler>();
        services.AddScoped<ApplyCleanupPlanJobHandler>();
        services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, BuildCleanupPreviewJobHandler>(
            JobKind.BuildCleanupPreview, replaySafe: true));
        services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, ApplyCleanupPlanJobHandler>(
            JobKind.ApplyCleanupPlan, replaySafe: false));
        services.AddSingleton<JobWorker>();
        return services.BuildServiceProvider(validateScopes: true);
    }

    private sealed class RecordingUnsubscribeTransport(bool holdResponse) : HttpMessageHandler
    {
        public System.Collections.Concurrent.ConcurrentQueue<Uri> Targets { get; } = new();
        public TaskCompletionSource RequestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseResponse { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Targets.Enqueue(request.RequestUri!);
            RequestStarted.TrySetResult();
            if (holdResponse) await ReleaseResponse.Task;
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }

    private sealed class RecordingCleanupWriter : IMailboxCleanupWriter
    {
        private readonly Lock _gate = new();
        private readonly List<(string Provider, string AccessToken, string MessageId, string DestinationId)> _moves = [];

        public IReadOnlyList<(string Provider, string AccessToken, string MessageId, string DestinationId)> Moves
        {
            get { lock (_gate) { return [.. _moves]; } }
        }

        public Task<CleanupWriteResult> MoveAsync(HttpClient client, string provider, string accessToken, string messageId,
            string destinationId, CancellationToken ct)
        {
            lock (_gate)
            {
                _moves.Add((provider, accessToken, messageId, destinationId));
            }
            return Task.FromResult(CleanupWriteResult.Moved);
        }
    }
}
