using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
    [PostgresFact]
    public async Task TwoOwnersStayIsolatedThroughTypedCopilotOutputAndConfirmedCleanup()
    {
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
            InboxDatabaseTest.Message("p1", "Sale ends today") with { Sender = "Shop <deals@shop.example>" });
        await test.SeedAsync(bob, bobMail,
            InboxDatabaseTest.Message("n1", "Bob's private newsletter") with { Sender = "News <news@example.test>" },
            InboxDatabaseTest.Message("p1", "Bob's private sale") with { Sender = "Shop <deals@shop.example>" });

        FakeAIAgent agent = null!;
        agent = new FakeAIAgent((Func<CancellationToken, Task<AgentResponse>>)(_ => Task.FromResult(Classify(agent.Runs[^1]))));
        var agents = new FakeAgentFactory(agent);
        var writer = new RecordingCleanupWriter();
        await using var services = WorkerServices(test, agents, writer);
        await using var aliceScope = await services.GetRequiredService<IServiceScopeFactory>()
            .CreateUserScopeAsync(new TestCurrentUser(alice).User);
        var jobs = aliceScope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
        var plans = aliceScope.ServiceProvider.GetRequiredService<CleanupPlanStore>();
        var worker = services.GetRequiredService<JobWorker>();
        await worker.StartAsync(default);
        try
        {
            // Typed Copilot output is validated and saved for the job's owner only.
            var classify = await RunAsync(jobs, new TabWorkRequest("classify", "mail", "Classify",
                Kind: JobKind.ClassifyMessages, ConnectionAlias: aliceMail));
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

            await using var bobScope = await services.GetRequiredService<IServiceScopeFactory>()
                .CreateUserScopeAsync(new TestCurrentUser(bob).User);
            var otherJobs = bobScope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
            var otherPlans = bobScope.ServiceProvider.GetRequiredService<CleanupPlanStore>();
            // A guessed job id is invisible to the other owner.
            Assert.Null(await otherJobs.GetByIdAsync(classify.Id));
            Assert.False(await otherJobs.CancelAsync(classify.Id));
            Assert.DoesNotContain(await otherJobs.GetAllAsync(), job => job.Id == classify.Id);

            // A preview reads only local state and never writes to the provider.
            var preview = await RunAsync(jobs, new TabWorkRequest("preview", "mail", "Prepare cleanup preview",
                Kind: JobKind.BuildCleanupPreview, ConnectionAlias: aliceMail));
            AssertCompleted(preview);
            var plan = Assert.IsType<CleanupPlanView>(await plans.GetLatestAsync(aliceMail, default));
            Assert.Equal(CleanupPlanStatus.Prepared, plan.Status);
            Assert.Equal(3, plan.Included);
            Assert.Null(await otherPlans.GetLatestAsync(aliceMail, default));
            Assert.Empty(writer.Moves);

            // Only the owner can confirm, and only the exact preview they saw.
            await Assert.ThrowsAsync<InvalidOperationException>(() => otherJobs.QueueAsync(Apply(aliceMail, plan, plan.Digest)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => jobs.QueueAsync(Apply(aliceMail, plan, "not-the-digest")));
            Assert.Empty(writer.Moves);

            var apply = await RunAsync(jobs, Apply(aliceMail, plan, plan.Digest));
            AssertCompleted(apply);
            Assert.Equal(
                [("n1", CleanupGrouping.GmailArchive), ("n2", CleanupGrouping.GmailArchive), ("p1", CleanupGrouping.GmailTrash)],
                writer.Moves.Select(move => (move.MessageId, move.DestinationId)).Order());
            Assert.All(writer.Moves, move => Assert.Equal((ConnectedAccountSettings.Google, "synthetic-access-alice-gmail"),
                (move.Provider, move.AccessToken)));
            Assert.Equal(["a1"], await GroupAsync(test, alice, aliceMail, InboxGroup.NeedsYou));
            Assert.Equal(["n1", "p1"], await GroupAsync(test, bob, bobMail, InboxGroup.LeftAlone));

            // Confirming again returns the finished job; nothing moves twice.
            var replay = await jobs.QueueAsync(Apply(aliceMail, plan, plan.Digest));
            Assert.Equal(apply.Id, replay.Id);
            Assert.Equal(3, writer.Moves.Count);
            Assert.Empty(await otherJobs.GetAllAsync());
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [PostgresFact]
    public async Task AConfirmedCleanupStopsBeforeAnyWriteWhenTheAccountCantMoveMail()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var alice = test.OwnerId;
        var (aliceMail, _) = await test.ConnectAsync(alice, ConnectedAccountSettings.Google, "alice-gmail", cleanup: true);
        await test.SeedAsync(alice, aliceMail,
            InboxDatabaseTest.Message("n1", "Weekly newsletter 1") with { Sender = "News <news@example.test>" },
            InboxDatabaseTest.Message("n2", "Weekly newsletter 2") with { Sender = "News <news@example.test>" });
        FakeAIAgent agent = null!;
        agent = new FakeAIAgent((Func<CancellationToken, Task<AgentResponse>>)(_ => Task.FromResult(Classify(agent.Runs[^1]))));
        var writer = new RecordingCleanupWriter();
        // Cleanup is enabled, but no Gmail cleanup writer is registered, so the account binds no move feature.
        await using var services = WorkerServices(test, new FakeAgentFactory(agent), writer, registerWriters: false);
        await using var aliceScope = await services.GetRequiredService<IServiceScopeFactory>()
            .CreateUserScopeAsync(new TestCurrentUser(alice).User);
        var jobs = aliceScope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
        var plans = aliceScope.ServiceProvider.GetRequiredService<CleanupPlanStore>();
        var worker = services.GetRequiredService<JobWorker>();
        await worker.StartAsync(default);
        try
        {
            AssertCompleted(await RunAsync(jobs, new TabWorkRequest("classify", "mail", "Classify",
                Kind: JobKind.ClassifyMessages, ConnectionAlias: aliceMail)));
            AssertCompleted(await RunAsync(jobs, new TabWorkRequest("preview", "mail", "Prepare cleanup preview",
                Kind: JobKind.BuildCleanupPreview, ConnectionAlias: aliceMail)));
            var plan = Assert.IsType<CleanupPlanView>(await plans.GetLatestAsync(aliceMail, default));
            Assert.Equal(2, plan.Included);

            var apply = await RunAsync(jobs, Apply(aliceMail, plan, plan.Digest));

            Assert.Contains("Reconnect the account and enable cleanup again", apply.Message, StringComparison.Ordinal);
            Assert.Empty(writer.Moves);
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
        [.. (await test.For(owner).GetRequiredService<InboxStore>().GetOverviewAsync(new InboxQuery(Mailbox: alias), default)).Group(group).Messages
            .Select(message => message.MessageId).Order()];

    private static ServiceProvider WorkerServices(InboxDatabaseTest test, IAgentFactory agents, RecordingCleanupWriter writer,
        bool registerWriters = true)
    {
        var services = new ServiceCollection();
        NewsRefreshTests.AddQueueServices(services, test.Factory);
        // Share the fixture's key ring and stores, so the worker reads the tokens and Inbox the fixture saved.
        services.AddSingleton(test.Services.GetRequiredService<IDataProtectionProvider>());
        services.AddSingleton(test.Services.GetRequiredService<ProtectedCache>());
        services.Configure<JobRunnerOptions>(options => options.PollInterval = TimeSpan.FromMilliseconds(20));
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<ConnectedAccountStore>();
        services.AddScoped<IConnectedAccountStore>(provider => provider.GetRequiredService<ConnectedAccountStore>());
        services.AddSingleton(TestAccountProviders.Settings(name => name switch
        {
            "GOOGLE_CLIENT_ID" => InboxDatabaseTest.GoogleClientId,
            "GOOGLE_CLIENT_SECRET" => "synthetic-secret",
            "TAYOS_CONNECTED_ACCOUNTS_ORIGIN" => "https://dashboard.example.test",
            _ => null
        }));
        // Tokens are valid for an hour, so no refresh is expected; a call would fail the apply.
        services.AddSingleton(Substitute.For<IDelegatedTokenRefresher>());
        services.AddHttpClient();
        services.AddScoped<InboxStore>();
        services.AddScoped<IMailContentSource>(provider => provider.GetRequiredService<InboxStore>());
        services.AddScoped<IMailClassificationStore>(provider => provider.GetRequiredService<InboxStore>());
        services.AddSingleton(agents);
        // Copilot options bind from configuration; an empty one keeps the defaults and no token.
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddTayOsCopilotJobs();
        services.AddScoped<CleanupPlanStore>();
        // Cleanup moves go through each account's real move feature, bound by the real providers, to the recording writer.
        services.AddOptions().AddSingleton<ConnectedAccountScopes>();
        SyncInboxJobHandler.AddConnectedAccountScopes(services);
        MailboxCleanupWriter.AddConnectedAccountScopes(services);
        services.AddKeyedSingleton<IAccountProvider>(ConnectedAccountProviders.Graph, (provider, _) =>
            new GraphAccountProvider(provider.GetRequiredService<TimeProvider>()));
        services.AddTestGoogle();
        services.RemoveAllKeyed<IMailboxCleanupWriter>(ConnectedAccountProviders.Google);
        foreach (var provider in registerWriters ? [ConnectedAccountProviders.Graph, ConnectedAccountProviders.Google] : Array.Empty<string>())
        {
            services.AddKeyedSingleton(provider, writer.For(provider));
        }
        ConnectedAccountResolver.Register(services);
        services.AddScoped<BuildCleanupPreviewJobHandler>();
        services.AddScoped<ApplyCleanupPlanJobHandler>();
        services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, BuildCleanupPreviewJobHandler>(
            JobKind.BuildCleanupPreview, replaySafe: true));
        services.AddSingleton(JobHandlerRegistration.For<DashboardJobPayload, ApplyCleanupPlanJobHandler>(
            JobKind.ApplyCleanupPlan, replaySafe: false));
        services.AddSingleton<JobWorker>();
        return services.BuildServiceProvider(validateScopes: true);
    }

    private sealed class RecordingCleanupWriter
    {
        private readonly Lock _gate = new();
        private readonly List<(string Provider, string AccessToken, string MessageId, string DestinationId)> _moves = [];

        public IReadOnlyList<(string Provider, string AccessToken, string MessageId, string DestinationId)> Moves
        {
            get { lock (_gate) { return [.. _moves]; } }
        }

        public IMailboxCleanupWriter For(string provider) => new Writer(this, provider);

        private sealed class Writer(RecordingCleanupWriter recording, string provider) : IMailboxCleanupWriter
        {
            public Task<CleanupWriteResult> MoveAsync(HttpClient client, string accessToken, string messageId, string destinationId,
                CancellationToken ct)
            {
                lock (recording._gate)
                {
                    recording._moves.Add((provider, accessToken, messageId, destinationId));
                }
                return Task.FromResult(CleanupWriteResult.Moved);
            }
        }
    }
}
