using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;
using static TayOs.Tests.Infrastructure.InboxDatabaseTest;

namespace TayOs.Tests;

/// <summary>
/// Inbox sync against PostgreSQL: token and cache-generation persistence, atomic saves, and grant and lease fences.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class InboxSyncScenarioTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task ARejectedGrantRequiresReconnectAndMakesCachedContentUnreachable()
    {
        // Arrange
        var refresher = new ScriptedRefresher();
        await using var test = await CreateAsync(postgres, refresher);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "First"));
        var good = await MailboxAsync(test);
        var generation = await GenerationAsync(test, alias);
        test.Provider.SetFailure(mailbox, AccountProviderFailure.ReconnectRequired);

        // Act
        var failure = await Record.ExceptionAsync(() => test.SyncAsync(test.OwnerId, alias));

        // Assert
        Assert.IsType<JobReconnectException>(failure);
        // One refresh was tried before the grant was treated as rejected.
        Assert.Equal(["synthetic-refresh"], refresher.Calls.Select(t => t.RefreshToken));
        var mailboxView = await MailboxAsync(test);
        Assert.Equal((InboxSyncStatus.Reconnect, "Reconnect the account to resume Inbox sync.", good.LastSuccessAtUtc),
            (mailboxView.Status, mailboxView.LastError, mailboxView.LastSuccessAtUtc));
        Assert.Equal(generation + 1, await GenerationAsync(test, alias));
        Assert.Equal(["a"], await MessageIdsAsync(test));
        Assert.Equal(MessageConnectionState.NeedsReconnect, Assert.Single((await test.Alice.Mail.Threads
            .ListRecentThreadsAsync(new MessageThreadQuery(), default)).Connections).State);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATokenThatExpiresBeforeOrDuringSyncIsRefreshedOnceAndSaved(bool expiresBeforeRead)
    {
        // Arrange
        var refresher = new ScriptedRefresher();
        await using var test = await CreateAsync(postgres, refresher);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        test.Provider.InboxPageSize = 1;
        test.Provider.Deliver(mailbox, Message("a", "First"), Message("b", "Second"), Message("c", "Third"));
        if (expiresBeforeRead)
        {
            var clock = test.Services.GetRequiredService<TimeProvider>();
            await ReconnectAsync(test, alias, "alice", "expiring-access", clock.GetUtcNow().AddMinutes(1));
        }
        else
        {
            test.Provider.BeforeInboxRead = (_, _) =>
            {
                test.Provider.RejectedAccessTokens.Add("synthetic-access-alice");
                return Task.CompletedTask;
            };
        }

        // Act
        await test.SyncAsync(test.OwnerId, alias);
        var syncTokens = test.Provider.InboxReads.Select(read => read.AccessToken).ToArray();
        test.Provider.InboxReads.Clear();
        await test.SyncAsync(test.OwnerId, alias);

        // Assert
        var refresh = Assert.Single(refresher.Calls);
        Assert.Equal("synthetic-refresh", refresh.RefreshToken);
        Assert.Equal(expiresBeforeRead ? "expiring-access" : "synthetic-access-alice", refresh.AccessToken);
        Assert.Equal(expiresBeforeRead ? ["refreshed-1", "refreshed-1", "refreshed-1"]
            : new[] { "synthetic-access-alice", "refreshed-1", "refreshed-1", "refreshed-1" }, syncTokens);
        Assert.Equal(["a", "b", "c"], await MessageIdsAsync(test));
        // The refreshed token was saved, so the next sync uses it without refreshing again.
        Assert.Equal("refreshed-1", Assert.Single(test.Provider.InboxReads).AccessToken);
    }

    [PostgresFact]
    public async Task ATokenStillRejectedAfterOneRefreshOrARejectedRefreshRequiresReconnect()
    {
        // Arrange
        var refresher = new ScriptedRefresher();
        await using var test = await CreateAsync(postgres, refresher);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "First"));
        test.Provider.RejectedAccessTokens.UnionWith(["synthetic-access-alice", "refreshed-1"]);

        // Act
        var stillRejected = await Record.ExceptionAsync(() => test.SyncAsync(test.OwnerId, alias));
        var rejectedReads = test.Provider.InboxReads.Select(r => r.AccessToken).ToArray();
        var refreshesAfterRejectedToken = refresher.Calls.Count;
        var afterRejectedToken = (await MailboxAsync(test)).Status;
        // A refresh the provider rejects requires reconnect too, and saves no tokens.
        await ReconnectAsync(test, alias, "alice", "synthetic-access-alice", DateTimeOffset.UtcNow.AddHours(1));
        refresher.OnRefresh = _ => throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        var refreshRejected = await Record.ExceptionAsync(() => test.SyncAsync(test.OwnerId, alias));
        var afterRejectedRefresh = (await MailboxAsync(test)).Status;
        test.Provider.RejectedAccessTokens.Clear();
        test.Provider.InboxReads.Clear();
        await test.SyncAsync(test.OwnerId, alias);

        // Assert
        Assert.IsType<JobReconnectException>(stillRejected);
        Assert.Equal(1, refreshesAfterRejectedToken);
        Assert.Equal(["synthetic-access-alice", "refreshed-1"], rejectedReads);
        Assert.Equal(InboxSyncStatus.Reconnect, afterRejectedToken);
        Assert.IsType<JobReconnectException>(refreshRejected);
        Assert.Equal(2, refresher.Calls.Count);
        Assert.Equal(InboxSyncStatus.Reconnect, afterRejectedRefresh);
        Assert.Equal("synthetic-access-alice", Assert.Single(test.Provider.InboxReads).AccessToken);
        Assert.Equal(["a"], await MessageIdsAsync(test));
    }

    [PostgresFact]
    public async Task ChangesReadWithAGrantSupersededDuringSyncAreRetriedWithTheNewerGrant()
    {
        // Arrange
        var refresher = new ScriptedRefresher();
        await using var test = await CreateAsync(postgres, refresher, embeddings: true);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        test.Provider.InboxPageSize = 1;
        test.Provider.Deliver(mailbox, Message("a", "First"), Message("b", "Second"));
        test.Provider.RejectedAccessTokens.Add("synthetic-access-alice");
        // The owner reconnects while the expired token is being refreshed; the newer grant is kept.
        refresher.OnRefresh = _ => ReconnectAsync(test, alias, "alice", "reconnected-access", DateTimeOffset.UtcNow.AddHours(1));

        // Act
        var failure = await Record.ExceptionAsync(() => test.SyncAsync(test.OwnerId, alias));
        var supersededReads = test.Provider.InboxReads.Select(r => r.AccessToken).ToArray();
        var savedAfterFailure = await MessageIdsAsync(test);
        var jobsAfterFailure = await test.Orchestrator.GetAllAsync();
        refresher.OnRefresh = null;
        test.Provider.InboxReads.Clear();
        await test.SyncAsync(test.OwnerId, alias);

        // Assert
        Assert.Equal("connection_changed", Assert.IsType<TransientJobException>(failure).ErrorCode);
        Assert.Equal(["synthetic-access-alice"], supersededReads);
        Assert.Empty(savedAfterFailure);
        Assert.DoesNotContain(jobsAfterFailure, job => job.Kind == MailJobKinds.EmbedMessages);
        Assert.All(test.Provider.InboxReads, read => Assert.Equal("reconnected-access", read.AccessToken));
        Assert.Equal(["a", "b"], await MessageIdsAsync(test));
        Assert.Single(await test.Orchestrator.GetAllAsync(), job => job.Kind == MailJobKinds.EmbedMessages);
    }

    [PostgresTheory]
    [InlineData(false, "Taylor OS could not save the Inbox right now. Sync will retry.")]
    [InlineData(true, "Taylor OS could not save the latest Inbox changes. Sync will retry.")]
    public async Task DatabaseFailuresWhileSavingKeepTheLastGoodSnapshot(bool rejectedBatch, string error)
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "First"));
        var good = await MailboxAsync(test);
        if (rejectedBatch)
            // The database rejects the batch, which rolls back.
            test.Provider.Deliver(mailbox, Message("c", "Third") with { Sender = new string('x', 300) });
        else
        {
            test.Provider.Deliver(mailbox, Message("b", "Second"));
            test.Faults.Arm(sql => sql.Contains("INSERT INTO mail.inbox_messages", StringComparison.Ordinal));
        }
        var job = await test.ClaimAsync(await QueueSyncAsync(test, alias));

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunClaimedAsync(job));

        // Assert
        if (rejectedBatch)
            Assert.IsAssignableFrom<DbUpdateException>(failure);
        else
            Assert.Equal("database_unavailable", Assert.IsType<TransientJobException>(failure).ErrorCode);
        await AssertFailedAsync(test, good, error);
    }

    [PostgresTheory]
    [InlineData("worker shutdown", InboxSyncStatus.Succeeded, null)]
    [InlineData("owner cancelled", InboxSyncStatus.Cancelled, "Sync was cancelled. Your saved Inbox was not changed.")]
    [InlineData("lease lost", InboxSyncStatus.Succeeded, null)]
    public async Task CancellationIsRecordedOnlyIfTheOwnerCancelledAndALostLeaseSavesNothing(string stop, InboxSyncStatus status,
        string? error)
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "First"));
        test.Provider.Deliver(mailbox, Message("b", "Second"));
        var id = await QueueSyncAsync(test, alias);
        using var shutdown = new CancellationTokenSource();
        bool? cancelAccepted = null;
        test.Provider.BeforeInboxRead = stop switch
        {
            // The worker stops an attempt, as on shutdown, without the owner cancelling it.
            "worker shutdown" => async (_, ct) =>
            {
                await shutdown.CancelAsync();
                ct.ThrowIfCancellationRequested();
            },
            // The owner cancels during the read.
            "owner cancelled" => async (_, _) => cancelAccepted = await test.Orchestrator.CancelAsync(id.ToString()),
            // The lease expires during the read.
            _ => async (_, _) =>
            {
                await using var db = test.Factory.CreateDbContext();
                await db.Database.ExecuteSqlAsync($"""UPDATE jobs.jobs SET "LeaseUntil" = clock_timestamp() - interval '1 second' WHERE "Id" = {id}""");
            }
        };
        var job = await test.ClaimAsync(id);

        // Act
        var failure = await Record.ExceptionAsync(() => test.ExecuteAsync(job, shutdown.Token));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.Equal(stop == "owner cancelled" ? true : null, cancelAccepted);
        var mailboxView = await MailboxAsync(test);
        Assert.Equal((status, error), (mailboxView.Status, mailboxView.LastError));
        Assert.Equal(["a"], await MessageIdsAsync(test));
    }

    private static Task<InboxDatabaseTest> CreateAsync(PostgresFixture postgres, ScriptedRefresher refresher, bool embeddings = false) =>
        InboxDatabaseTest.CreateAsync(postgres, services =>
        {
            services.AddSingleton<IDelegatedTokenRefresher>(refresher);
            // Refreshing needs the provider's registration, though the refresher here makes no network call.
            services.AddSingleton(TestAccountProviders.Settings(name => name switch
            {
                "GOOGLE_CLIENT_ID" => GoogleClientId,
                "GOOGLE_CLIENT_SECRET" => "synthetic-secret",
                "TAYOS_CONNECTED_ACCOUNTS_ORIGIN" => "https://accounts.example.test",
                _ => null
            }));
            if (embeddings)
            {
                services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new KeywordEmbeddings());
            }
        });

    private static async Task<Guid> QueueSyncAsync(InboxDatabaseTest test, string alias) =>
        Guid.Parse((await test.Orchestrator.QueueAsync(new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail", "Refresh Inbox",
            Kind: MailJobKinds.SyncInbox, ConnectionAlias: alias))).Id);

    internal static async Task ReconnectAsync(InboxDatabaseTest test, string alias, string subject, string accessToken, DateTimeOffset expires)
    {
        var accounts = test.Alice.AccountConnections();
        var target = await accounts.GetReconnectTargetAsync(ConnectedAccountProviders.Google, alias, default);
        Assert.Equal("reconnected", await accounts.SaveAsync(ConnectedAccountProviders.Google, target,
            new ProviderAccount(subject, $"{subject}@example.test"), new DelegatedTokens(accessToken, "synthetic-refresh", expires, GoogleClientId),
            default, access: MailAccountAccess.Read));
    }

    internal static async Task<long> GenerationAsync(InboxDatabaseTest test, string alias, string provider = ConnectedAccountProviders.Google) =>
        (await test.Alice.AccountStore(provider).GetCacheScopeAsync(alias, default))!.Value.Generation;

    private static async Task<InboxMailboxView> MailboxAsync(InboxDatabaseTest test) =>
        Assert.Single((await test.Inbox.GetOverviewAsync(new InboxQuery(), default)).Mailboxes);

    private static async Task<List<string>> MessageIdsAsync(InboxDatabaseTest test) =>
        [.. (await test.Inbox.GetOverviewAsync(new InboxQuery(), default)).Messages.Select(m => m.MessageId).Order(StringComparer.Ordinal)];

    private static async Task AssertFailedAsync(InboxDatabaseTest test, InboxMailboxView good, string error)
    {
        var mailbox = await MailboxAsync(test);
        Assert.Equal((InboxSyncStatus.Failed, error, good.LastSuccessAtUtc), (mailbox.Status, mailbox.LastError, mailbox.LastSuccessAtUtc));
        Assert.True(mailbox.LastAttemptAtUtc >= good.LastAttemptAtUtc);
        Assert.Equal(["a"], await MessageIdsAsync(test));
    }

    /// <summary>Refreshes delegated tokens without a network call, as <c>refreshed-N</c>, unless a test scripts the refresh.</summary>
    internal sealed class ScriptedRefresher : IDelegatedTokenRefresher
    {
        public List<DelegatedTokens> Calls { get; } = [];
        public Func<DelegatedTokens, Task>? OnRefresh { get; set; }

        public async Task<DelegatedTokens> RefreshAsync(HttpClient client, AccountProviderRegistration registration, DelegatedTokens tokens,
            DateTimeOffset now, CancellationToken ct)
        {
            Calls.Add(tokens);
            if (OnRefresh is { } refresh)
            {
                await refresh(tokens);
            }
            return tokens with { AccessToken = $"refreshed-{Calls.Count}", ExpiresAtUtc = now.AddHours(1) };
        }
    }
}
