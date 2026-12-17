using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Fakes;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Integration")]
public sealed class InboxSyncTests
{
    private static readonly DateTimeOffset Received = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SyncTakesASnapshotThenAppliesIncrementalChangesWithoutProviderWrites()
    {
        await using var test = await InboxTest.CreateAsync();
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, "google", "alice-gmail");
        test.Provider.InboxPageSize = 2;
        test.Provider.Deliver(mailbox, Message("a", "Invoice"), Message("b", "Lunch?"), Message("c", "Newsletter"));

        Assert.Equal(WorkItemStatus.Completed, (await test.SyncAsync(test.OwnerId, alias)).Status);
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

    [Fact]
    public async Task ExpiredCursorIsResetAndTheSnapshotIsRebuilt()
    {
        await using var test = await InboxTest.CreateAsync();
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

    [Fact]
    public async Task FailedRefreshKeepsTheLastGoodSnapshotAndCursor()
    {
        await using var test = await InboxTest.CreateAsync();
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

        test.Provider.SetFailure(mailbox, EmailProviderFailure.ReconnectRequired);
        Assert.Equal(WorkItemStatus.Reconnect, (await test.SyncAsync(test.OwnerId, alias)).Status);
        Assert.Equal(InboxSyncStatus.Reconnect, (await test.ReadStateAsync(test.OwnerId, alias)).Status);
        Assert.Single((await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages);

        test.Provider.SetFailure(mailbox, null);
        Assert.Equal(WorkItemStatus.Completed, (await test.SyncAsync(test.OwnerId, alias)).Status);
        Assert.Equal(["b", "c"], (await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.Select(m => m.MessageId).Order());
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [Fact]
    public async Task ChangesThatCannotBeSavedAreReportedAndKeepTheLastGoodSnapshot()
    {
        await using var test = await InboxTest.CreateAsync();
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

    [Fact]
    public async Task OwnersNeverSeeEachOthersMessagesCursorsOrClassifications()
    {
        await using var test = await InboxTest.CreateAsync();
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

    [Fact]
    public async Task CopilotClassificationReadsTheSyncedInboxAndSavesOnlyUnchangedContent()
    {
        await using var test = await InboxTest.CreateAsync();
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

        // A result for content that changed after it was read is not saved.
        var read = await test.Inbox.ReadMessagesAsync(test.OwnerId, alias, 10, default);
        test.Provider.Deliver(mailbox, Message("b", "Contract withdrawn"));
        await test.SyncAsync(test.OwnerId, alias);
        await test.Inbox.SaveAsync(test.OwnerId, alias, read.Where(m => m.Id.EndsWith(":b", StringComparison.Ordinal))
            .Select(m => new MailClassification(m.Id, m.Subject, MailCategory.Reply, "Stale.")).ToList(), default);
        Assert.Null((await test.Inbox.GetOverviewAsync(test.OwnerId, default)).Messages.Single(m => m.MessageId == "b").Attention);
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [Fact]
    public async Task SchedulerOnlyEnqueuesDueSyncJobs()
    {
        await using var test = await InboxTest.CreateAsync(startWorker: false);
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
        public FakeEmailProvider Provider { get; } = new();
        public IDbContextFactory<TayOsDbContext> Factory { get; } = database.CreateContextFactory();
        public InboxStore Inbox => Services.GetRequiredService<InboxStore>();
        public IAgentOrchestratorService Orchestrator => Services.GetRequiredService<IAgentOrchestratorService>();
        private JobWorker? _worker;

        public static async Task<InboxTest> CreateAsync(bool startWorker = true)
        {
            var test = new InboxTest(await PostgresTestDatabase.CreateAppMigratedAsync());
            try
            {
                var users = new AppUserStore(test.Factory);
                test.OwnerId = await users.ResolveAsync("https://login.example.test", "alice", null, default);
                test.OtherOwnerId = await users.ResolveAsync("https://login.example.test", "bob", null, default);
                test.Services = test.BuildServices();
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

        private ServiceProvider BuildServices()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.Configure<JobRunnerOptions>(options =>
            {
                options.PollInterval = TimeSpan.FromMilliseconds(50);
                options.LeaseDuration = TimeSpan.FromSeconds(10);
                options.MaxAttempts = 1;
            });
            services.Configure<InboxSyncOptions>(_ => { });
            services.AddSingleton(Factory);
            services.AddSingleton<OwnerScopedDbContextFactory>();
            services.AddSingleton<JobSignals>();
            services.AddSingleton<PostgresJobQueue>();
            services.AddSingleton<IAgentOrchestratorService, PostgresAgentOrchestrator>();
            services.AddSingleton<JobWorker>();
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            services.AddSingleton(new ConnectedAccountSettings(_ => null));
            services.AddSingleton<ConnectedAccountStore>();
            services.AddSingleton<InboxStore>();
            services.AddSingleton<InboxSyncScheduler>();
            services.AddHttpClient();
            services.AddKeyedSingleton<IEmailProvider>("google", Provider);
            services.AddKeyedSingleton<IEmailProvider>("graph", Provider);
            services.AddScoped<SyncInboxJobHandler>();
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
                new DelegatedTokens("synthetic-access", "synthetic-refresh", DateTimeOffset.UtcNow.AddHours(1), "synthetic-client"), default));
            var account = (await store.ListAsync(ownerId, default)).Single(a => a.Provider == provider && a.DisplayName == $"{subject}@example.test");
            return (account.Id, Provider.Seed(ownerId, subject, $"{subject}@example.test"));
        }

        public FakeAIAgent Agent { get; set; } = new();

        public Task<WorkItemProgress> SyncAsync(Guid ownerId, string alias) => RunAsync(ownerId, alias, JobKind.SyncInbox);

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
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (true)
            {
                var item = await Orchestrator.GetByIdAsync(ownerId, queued.Id, timeout.Token);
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
}
