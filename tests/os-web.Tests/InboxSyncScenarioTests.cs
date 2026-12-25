using System.Text.Json;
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
/// Inbox sync through <c>AddMail()</c>: snapshots and incremental reads, failures that keep the last good snapshot,
/// reconnects, token refresh, and the grant and lease fences on every save.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class InboxSyncScenarioTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task ASnapshotIsFollowedByIncrementalChangesFromEveryPageWithoutProviderWrites()
    {
        var refresher = new ScriptedRefresher();
        await using var test = await CreateAsync(postgres, refresher);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        test.Provider.InboxPageSize = 2;
        test.Provider.Deliver(mailbox, Message("a", "Invoice"), Message("b", "Lunch?"), Message("c", "Newsletter"));

        var first = await test.SyncAsync(test.OwnerId, alias);

        Assert.Equal("3 new, 0 updated, 0 removed", Assert.Single(first.Result.Summaries).Value);
        Assert.Equal("Inbox synced. No mailbox changes were made.", first.Message);
        Assert.Equal([null, "page:0:0:2:full"], test.Provider.InboxReads.Select(r => r.Cursor));
        Assert.Equal(["a", "b", "c"], await MessageIdsAsync(test));

        test.Provider.InboxPageSize = 1;
        test.Provider.Deliver(mailbox, Message("d", "New request"), Message("b", "Lunch moved"));
        test.Provider.RemoveFromInbox(mailbox, "c");
        test.Provider.InboxReads.Clear();
        var second = await test.SyncAsync(test.OwnerId, alias);

        // Three delta pages are saved as one batch from the snapshot's cursor.
        Assert.Equal("1 new, 1 updated, 1 removed", Assert.Single(second.Result.Summaries).Value);
        Assert.Equal(3, test.Provider.InboxReads.Count);
        Assert.StartsWith("fake:0:", test.Provider.InboxReads[0].Cursor, StringComparison.Ordinal);
        var messages = (await test.Inbox.GetOverviewAsync(new InboxQuery(), default)).Messages;
        Assert.Equal(["a", "b", "d"], messages.Select(m => m.MessageId).Order());
        Assert.Equal("Lunch moved", messages.Single(m => m.MessageId == "b").Subject);
        Assert.All(test.Provider.InboxReads, read => Assert.Equal("synthetic-access-alice", read.AccessToken));
        Assert.Empty(test.Provider.AttemptedWrites);
        Assert.Empty(refresher.Calls);
    }

    [PostgresFact]
    public async Task AnExpiredOrTooLargeCursorIsReplacedWithAFullSnapshot()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "Keep"), Message("b", "Gone while expired"));
        test.Provider.RemoveFromInbox(mailbox, "b");
        test.Provider.ExpireCursors(mailbox);

        var reset = await test.SyncAsync(test.OwnerId, alias);

        Assert.Equal("0 new, 0 updated, 1 removed after a full refresh", Assert.Single(reset.Result.Summaries).Value);
        Assert.Null(test.Provider.InboxReads[^1].Cursor);
        Assert.Equal(["a"], await MessageIdsAsync(test));

        // A backlog of more pages than one sync reads is replaced by a snapshot, which fits in larger pages.
        test.Provider.InboxPageSize = 1;
        test.Provider.Deliver(mailbox, Enumerable.Range(0, 201).Select(i => Message($"m{i:D3}", "Backlog")).ToArray());
        test.Provider.BeforeInboxRead = (request, _) =>
        {
            if (request.Cursor is null)
            {
                test.Provider.InboxPageSize = 500;
            }
            return Task.CompletedTask;
        };
        test.Provider.InboxReads.Clear();

        var backlog = await test.SyncAsync(test.OwnerId, alias);

        Assert.Equal("201 new, 0 updated, 0 removed after a full refresh", Assert.Single(backlog.Result.Summaries).Value);
        Assert.Equal(201, test.Provider.InboxReads.Count);
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [PostgresFact]
    public async Task FailedReadsKeepTheLastGoodSnapshotAndCursorAndAreRetried()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "First"));
        var good = await MailboxAsync(test);
        var generation = await GenerationAsync(test, alias);

        // The first page of the refresh succeeds and the second fails; nothing from the refresh is saved.
        test.Provider.InboxPageSize = 1;
        test.Provider.Deliver(mailbox, Message("b", "Second"), Message("c", "Third"));
        test.Provider.FailInboxReadAfter(mailbox, 1, AccountProviderFailure.Transient);
        await Assert.ThrowsAsync<TransientJobException>(() => test.SyncAsync(test.OwnerId, alias));
        await AssertFailedAsync(test, good, "The provider was temporarily unavailable. Sync will retry.");
        var goodCursor = test.Provider.InboxReads[0].Cursor;

        foreach (var (failure, message) in new[]
        {
            (AccountProviderFailure.Throttled, "The provider asked Taylor OS to slow down. Sync will retry."),
            (AccountProviderFailure.Transient, "The provider was temporarily unavailable. Sync will retry.")
        })
        {
            test.Provider.SetFailure(mailbox, failure);
            await Assert.ThrowsAsync<TransientJobException>(() => test.SyncAsync(test.OwnerId, alias));
            await AssertFailedAsync(test, good, message);
        }
        test.Provider.SetFailure(mailbox, null);

        foreach (var unreachable in new Exception[] { new HttpRequestException("Synthetic"), new JsonException("Synthetic") })
        {
            test.Provider.BeforeInboxRead = (_, _) => Task.FromException(unreachable);
            await Assert.ThrowsAsync<TransientJobException>(() => test.SyncAsync(test.OwnerId, alias));
            await AssertFailedAsync(test, good, "The provider could not be reached. Sync will retry.");
        }
        test.Provider.BeforeInboxRead = null;
        Assert.Equal(generation, await GenerationAsync(test, alias));

        test.Provider.InboxReads.Clear();
        Assert.Equal("2 new, 0 updated, 0 removed", Assert.Single((await test.SyncAsync(test.OwnerId, alias)).Result.Summaries).Value);
        Assert.Equal(goodCursor, test.Provider.InboxReads[0].Cursor);
        Assert.Equal(InboxSyncStatus.Succeeded, (await MailboxAsync(test)).Status);
    }

    [PostgresFact]
    public async Task ARejectedGrantRequiresReconnectAndMakesCachedContentUnreachable()
    {
        var refresher = new ScriptedRefresher();
        await using var test = await CreateAsync(postgres, refresher);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "First"));
        var good = await MailboxAsync(test);
        var generation = await GenerationAsync(test, alias);
        test.Provider.SetFailure(mailbox, AccountProviderFailure.ReconnectRequired);

        await Assert.ThrowsAsync<JobReconnectException>(() => test.SyncAsync(test.OwnerId, alias));

        // One refresh was tried before the grant was treated as rejected.
        Assert.Equal(["synthetic-refresh"], refresher.Calls.Select(t => t.RefreshToken));
        var mailboxView = await MailboxAsync(test);
        Assert.Equal((InboxSyncStatus.Reconnect, "Reconnect the account to resume Inbox sync.", good.LastSuccessAtUtc),
            (mailboxView.Status, mailboxView.LastError, mailboxView.LastSuccessAtUtc));
        Assert.Equal(generation + 1, await GenerationAsync(test, alias));
        Assert.Equal(["a"], await MessageIdsAsync(test));
        Assert.Equal(MessageConnectionState.NeedsReconnect, Assert.Single((await test.Alice.GetRequiredService<ITayOsUser>().Mail.Threads
            .ListRecentThreadsAsync(new MessageThreadQuery(), default)).Connections).State);
    }

    [PostgresFact]
    public async Task ReconnectingBeforeGrantBindingRetriesWithoutInvalidatingTheNewGeneration()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "First"));
        var generation = await GenerationAsync(test, alias);
        var queued = await QueueSyncAsync(test, alias);

        // Run after the revision projection but before the resolver reads the delegated grant.
        test.Faults.ArmBefore(sql => sql.Contains("FROM google.accounts", StringComparison.Ordinal)
            && sql.Contains("\"ProtectedTokens\"", StringComparison.Ordinal) && sql.Contains("LIMIT 2", StringComparison.Ordinal),
            () => ReconnectAsync(test, alias, "alice", "reconnected-access", DateTimeOffset.UtcNow.AddHours(1)));

        var failure = await Assert.ThrowsAsync<TransientJobException>(() => test.RunAsync(queued));

        Assert.Equal("connection_changed", failure.ErrorCode);
        Assert.Equal(generation + 1, await GenerationAsync(test, alias));
        Assert.Empty(test.Provider.InboxReads);
    }

    [PostgresFact]
    public async Task AMissingGrantRequiresReconnectAndACalendarOnlyAccountDoesNotReadMail()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        test.Provider.Deliver(mailbox, Message("a", "First"));
        var queued = await QueueSyncAsync(test, alias);
        await using (var db = test.Factory.CreateDbContext())
        {
            await db.Database.ExecuteSqlAsync($"""DELETE FROM google.accounts WHERE "OwnerId" = {test.OwnerId} AND "Alias" = {alias}""");
        }

        await Assert.ThrowsAsync<JobReconnectException>(() => test.RunAsync(queued));

        // A calendar-only grant binds no Inbox feature.
        var user = test.Alice.GetRequiredService<ITayOsUser>();
        await user.Providers.SetEnabledAsync(ConnectedAccountProviders.Graph, true, default);
        var accounts = test.Alice.GetRequiredService<AccountConnections>();
        Assert.Equal("connected", await accounts.SaveAsync(ConnectedAccountProviders.Graph, null, new ProviderAccount("calendar", "Calendar only"),
            new DelegatedTokens("synthetic-access-calendar", "synthetic-refresh", DateTimeOffset.UtcNow.AddHours(1), GoogleClientId), default,
            access: ConnectedAccountAccess.CalendarRead));
        var calendar = (await user.ReadAccountsAsync(default)).Single(a => a.DisplayName == "Calendar only").Alias;
        var generation = await GenerationAsync(test, calendar, ConnectedAccountProviders.Graph);

        var missingAccess = await Assert.ThrowsAsync<JobFailedException>(() => test.SyncAsync(test.OwnerId, calendar));
        Assert.Contains("Add read mail access", missingAccess.UserMessage);

        Assert.Empty(test.Provider.InboxReads);
        Assert.Empty((await test.Inbox.GetOverviewAsync(new InboxQuery(), default)).Messages);
        Assert.Equal(generation, await GenerationAsync(test, calendar, ConnectedAccountProviders.Graph));
    }

    [PostgresFact]
    public async Task AnAccessTokenThatExpiresMidSyncIsRefreshedOnceAndSaved()
    {
        var refresher = new ScriptedRefresher();
        await using var test = await CreateAsync(postgres, refresher);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        test.Provider.InboxPageSize = 1;
        test.Provider.Deliver(mailbox, Message("a", "First"), Message("b", "Second"), Message("c", "Third"));
        // The token was valid when the sync started and expires after the first read.
        test.Provider.BeforeInboxRead = (_, _) =>
        {
            test.Provider.RejectedAccessTokens.Add("synthetic-access-alice");
            return Task.CompletedTask;
        };

        await test.SyncAsync(test.OwnerId, alias);

        Assert.Equal(["synthetic-refresh"], refresher.Calls.Select(t => t.RefreshToken));
        Assert.Equal(["synthetic-access-alice", "refreshed-1", "refreshed-1", "refreshed-1"],
            test.Provider.InboxReads.Select(r => r.AccessToken));
        Assert.Equal(["a", "b", "c"], await MessageIdsAsync(test));

        // The refreshed token was saved, so the next sync uses it without refreshing again.
        test.Provider.InboxReads.Clear();
        await test.SyncAsync(test.OwnerId, alias);
        Assert.Equal("refreshed-1", Assert.Single(test.Provider.InboxReads).AccessToken);
        Assert.Single(refresher.Calls);
    }

    [PostgresFact]
    public async Task ATokenNearExpiryIsRefreshedBeforeTheFirstRead()
    {
        var refresher = new ScriptedRefresher();
        await using var test = await CreateAsync(postgres, refresher);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "First"));
        Assert.Empty(refresher.Calls);

        // Within the two-minute margin, the token is refreshed before it is used.
        await ReconnectAsync(test, alias, "alice", "expiring-access", DateTimeOffset.UtcNow.AddMinutes(1));
        await test.SyncAsync(test.OwnerId, alias);

        Assert.Equal("expiring-access", Assert.Single(refresher.Calls).AccessToken);
        Assert.Equal(["refreshed-1"], test.Provider.InboxReads.Select(r => r.AccessToken));
    }

    [PostgresFact]
    public async Task ATokenStillRejectedAfterOneRefreshOrARejectedRefreshRequiresReconnect()
    {
        var refresher = new ScriptedRefresher();
        await using var test = await CreateAsync(postgres, refresher);
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "First"));
        test.Provider.RejectedAccessTokens.UnionWith(["synthetic-access-alice", "refreshed-1"]);

        await Assert.ThrowsAsync<JobReconnectException>(() => test.SyncAsync(test.OwnerId, alias));

        Assert.Single(refresher.Calls);
        Assert.Equal(["synthetic-access-alice", "refreshed-1"], test.Provider.InboxReads.Select(r => r.AccessToken));
        Assert.Equal(InboxSyncStatus.Reconnect, (await MailboxAsync(test)).Status);

        // A refresh the provider rejects requires reconnect too, and saves no tokens.
        await ReconnectAsync(test, alias, "alice", "synthetic-access-alice", DateTimeOffset.UtcNow.AddHours(1));
        refresher.OnRefresh = _ => throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        test.Provider.InboxReads.Clear();

        await Assert.ThrowsAsync<JobReconnectException>(() => test.SyncAsync(test.OwnerId, alias));

        Assert.Equal(2, refresher.Calls.Count);
        Assert.Equal(InboxSyncStatus.Reconnect, (await MailboxAsync(test)).Status);
        test.Provider.RejectedAccessTokens.Clear();
        test.Provider.InboxReads.Clear();
        await test.SyncAsync(test.OwnerId, alias);
        Assert.Equal("synthetic-access-alice", Assert.Single(test.Provider.InboxReads).AccessToken);
        Assert.Equal(["a"], await MessageIdsAsync(test));
    }

    [PostgresFact]
    public async Task ChangesReadWithAGrantSupersededDuringSyncAreRetriedWithTheNewerGrant()
    {
        var refresher = new ScriptedRefresher();
        await using var test = await CreateAsync(postgres, refresher, embeddings: true);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        test.Provider.InboxPageSize = 1;
        test.Provider.Deliver(mailbox, Message("a", "First"), Message("b", "Second"));
        test.Provider.RejectedAccessTokens.Add("synthetic-access-alice");
        // The owner reconnects while the expired token is being refreshed; the newer grant is kept.
        refresher.OnRefresh = _ => ReconnectAsync(test, alias, "alice", "reconnected-access", DateTimeOffset.UtcNow.AddHours(1));

        var failure = await Assert.ThrowsAsync<TransientJobException>(() => test.SyncAsync(test.OwnerId, alias));

        Assert.Equal("connection_changed", failure.ErrorCode);
        Assert.Equal(["synthetic-access-alice", "refreshed-1", "refreshed-1"], test.Provider.InboxReads.Select(r => r.AccessToken));
        Assert.Empty(await MessageIdsAsync(test));
        Assert.DoesNotContain(await test.Orchestrator.GetAllAsync(), job => job.Kind == MailJobKinds.EmbedMessages);

        refresher.OnRefresh = null;
        test.Provider.InboxReads.Clear();
        await test.SyncAsync(test.OwnerId, alias);

        Assert.All(test.Provider.InboxReads, read => Assert.Equal("reconnected-access", read.AccessToken));
        Assert.Equal(["a", "b"], await MessageIdsAsync(test));
        Assert.Single(await test.Orchestrator.GetAllAsync(), job => job.Kind == MailJobKinds.EmbedMessages);
    }

    [PostgresFact]
    public async Task ASavedSyncQueuesIndexingOnlyWhenEmbeddingsAreEnabled()
    {
        await using (var disabled = await InboxDatabaseTest.CreateAsync(postgres))
        {
            var (alias, _) = await disabled.ConnectAsync(disabled.OwnerId, ConnectedAccountProviders.Google, "alice");
            await disabled.SeedAsync(disabled.OwnerId, alias, Message("a", "First"));
            Assert.DoesNotContain(await disabled.Orchestrator.GetAllAsync(), job => job.Kind == MailJobKinds.EmbedMessages);
        }

        await using var enabled = await CreateAsync(postgres, new ScriptedRefresher(), embeddings: true);
        var (enabledAlias, _) = await enabled.ConnectAsync(enabled.OwnerId, ConnectedAccountProviders.Google, "alice");
        await enabled.SeedAsync(enabled.OwnerId, enabledAlias, Message("a", "First"));
        var embed = Assert.Single(await enabled.Orchestrator.GetAllAsync(), job => job.Kind == MailJobKinds.EmbedMessages);
        Assert.Equal((enabledAlias, WorkItemStatus.Queued), (embed.ConnectionAlias, embed.Status));
    }

    [PostgresFact]
    public async Task DatabaseFailuresWhileSavingKeepTheLastGoodSnapshot()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "First"));
        var good = await MailboxAsync(test);

        test.Provider.Deliver(mailbox, Message("b", "Second"));
        test.Faults.Arm(sql => sql.Contains("INSERT INTO mail.inbox_messages", StringComparison.Ordinal));
        var transient = await Assert.ThrowsAsync<TransientJobException>(() => test.SyncAsync(test.OwnerId, alias));
        Assert.Equal("database_unavailable", transient.ErrorCode);
        await AssertFailedAsync(test, good, "Taylor OS could not save the Inbox right now. Sync will retry.");

        // A batch the database rejects rolls back and is reported.
        test.Provider.Deliver(mailbox, Message("c", "Third") with { Sender = new string('x', 300) });
        await RunUnfinishedAsync<DbUpdateException>(test, await QueueSyncAsync(test, alias));
        await AssertFailedAsync(test, good, "Taylor OS could not save the latest Inbox changes. Sync will retry.");
    }

    [PostgresFact]
    public async Task CancellationIsRecordedOnlyIfTheOwnerCancelledAndALostLeaseSavesNothing()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        await test.SeedAsync(test.OwnerId, alias, Message("a", "First"));
        test.Provider.Deliver(mailbox, Message("b", "Second"));

        // The worker stops an attempt, as on shutdown, without the owner cancelling it.
        using (var shutdown = new CancellationTokenSource())
        {
            test.Provider.BeforeInboxRead = async (_, ct) =>
            {
                await shutdown.CancelAsync();
                ct.ThrowIfCancellationRequested();
            };
            await RunUnfinishedAsync<OperationCanceledException>(test, await QueueSyncAsync(test, alias), shutdown.Token);
            Assert.Equal(InboxSyncStatus.Succeeded, (await MailboxAsync(test)).Status);
        }

        // The owner cancels during the read: nothing is saved, and the cancellation is shown.
        var cancelled = await QueueSyncAsync(test, alias);
        test.Provider.BeforeInboxRead = async (_, _) => Assert.True(await test.Orchestrator.CancelAsync(cancelled.ToString()));
        await RunUnfinishedAsync<OperationCanceledException>(test, cancelled);
        var mailboxView = await MailboxAsync(test);
        Assert.Equal((InboxSyncStatus.Cancelled, "Sync was cancelled. Your saved Inbox was not changed."),
            (mailboxView.Status, mailboxView.LastError));
        Assert.Equal(["a"], await MessageIdsAsync(test));

        // A lease that expired during the read saves nothing and records nothing.
        var lost = await QueueSyncAsync(test, alias);
        test.Provider.BeforeInboxRead = async (_, _) =>
        {
            await using var db = test.Factory.CreateDbContext();
            await db.Database.ExecuteSqlAsync($"""UPDATE jobs.jobs SET "LeaseUntil" = clock_timestamp() - interval '1 second' WHERE "Id" = {lost}""");
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => test.RunAsync(lost));
        Assert.Equal(InboxSyncStatus.Cancelled, (await MailboxAsync(test)).Status);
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

    // Runs a job whose attempt stops without an outcome, then ends it as the worker would so the next sync can be claimed.
    private static async Task RunUnfinishedAsync<TException>(InboxDatabaseTest test, Guid id, CancellationToken ct = default)
        where TException : Exception
    {
        var job = await test.ClaimAsync(id);
        await Assert.ThrowsAnyAsync<TException>(() => test.ExecuteAsync(job, ct));
        Assert.True(await test.System.GetRequiredService<IJobLeaseStore>().FinishAsync(job, WorkItemStatus.Failed, "Stopped.", null, null,
            TimeSpan.Zero, default));
    }

    internal static async Task ReconnectAsync(InboxDatabaseTest test, string alias, string subject, string accessToken, DateTimeOffset expires)
    {
        var accounts = test.Alice.GetRequiredService<AccountConnections>();
        var target = await accounts.GetReconnectTargetAsync(ConnectedAccountProviders.Google, alias, default);
        Assert.Equal("reconnected", await accounts.SaveAsync(ConnectedAccountProviders.Google, target,
            new ProviderAccount(subject, $"{subject}@example.test"), new DelegatedTokens(accessToken, "synthetic-refresh", expires, GoogleClientId),
            default, access: ConnectedAccountAccess.MailRead));
    }

    internal static async Task<long> GenerationAsync(InboxDatabaseTest test, string alias, string provider = ConnectedAccountProviders.Google) =>
        (await test.Alice.GetRequiredService<ITayOsUser>().AccountStore(provider).GetCacheScopeAsync(alias, default))!.Value.Generation;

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
