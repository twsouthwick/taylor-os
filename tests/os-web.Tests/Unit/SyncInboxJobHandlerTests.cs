using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NSubstitute;
using NSubstitute.Extensions;
using NSubstitute.ExceptionExtensions;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Fakes;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class SyncInboxJobHandlerTests
{
    private const string Alias = "alice-gmail";
    private const string GoogleClientId = "synthetic-client.apps.googleusercontent.com";
    private static readonly DateTimeOffset Received = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly DashboardJobPayload Payload = new("mail", "Sync Inbox", null);

    [Fact]
    public async Task ASnapshotIsFollowedByIncrementalChangesWithoutProviderWrites()
    {
        var test = new Harness();
        test.Provider.InboxPageSize = 2;
        test.Provider.Deliver(test.Mailbox, Message("a", "Invoice"), Message("b", "Lunch?"), Message("c", "Newsletter"));

        var first = await test.RunAsync();

        var snapshot = Assert.Single(test.Applied);
        Assert.Equal(["a", "b", "c"], snapshot.Upserts.Select(m => m.Id).Order());
        Assert.Equal((true, false), (snapshot.IsFullSnapshot, snapshot.CursorReset));
        Assert.StartsWith("fake:", snapshot.Cursor, StringComparison.Ordinal);
        Assert.Equal([null, "page:0:0:2:full"], test.Provider.InboxReads.Select(r => r.Cursor));
        Assert.Equal("3 new, 0 updated, 0 removed", Assert.Single(first.Result.Summaries).Value);
        Assert.Equal("Inbox synced. No mailbox changes were made.", first.Message);

        test.Provider.Deliver(test.Mailbox, Message("d", "New request"), Message("b", "Lunch moved"));
        test.Provider.RemoveFromInbox(test.Mailbox, "c");
        await test.RunAsync();

        var delta = test.Applied[1];
        Assert.False(delta.IsFullSnapshot);
        Assert.Equal(["b", "d"], delta.Upserts.Select(m => m.Id).Order());
        Assert.Equal("Lunch moved", delta.Upserts.Single(m => m.Id == "b").Subject);
        Assert.Equal(["c"], delta.Removed);
        Assert.Equal(snapshot.Cursor, test.Provider.InboxReads[2].Cursor);
        Assert.All(test.Provider.InboxReads, r => Assert.Equal("synthetic-access", r.AccessToken));
        Assert.All(test.Fences, fence => Assert.Equal((test.Grant.Revision, test.Execution.Lease), (fence.GrantRevision, fence.Lease)));
        Assert.Empty(test.Provider.AttemptedWrites);
        Assert.Empty(test.TokenEndpoint.RefreshTokens);
    }

    [Fact]
    public async Task IncrementalChangesFromEveryPageAreAppliedInOneBatch()
    {
        var test = new Harness();
        test.Provider.Deliver(test.Mailbox, Message("a", "First"));
        await test.RunAsync();
        test.Provider.InboxPageSize = 1;
        test.Provider.Deliver(test.Mailbox, Message("b", "Second"), Message("c", "Third"));
        test.Provider.RemoveFromInbox(test.Mailbox, "a");

        await test.RunAsync();

        var batch = test.Applied[1];
        Assert.Equal(3, test.Provider.InboxReads.Count - 1);
        Assert.Equal(["b", "c"], batch.Upserts.Select(m => m.Id).Order());
        Assert.Equal(["a"], batch.Removed);
        Assert.False(batch.IsFullSnapshot);
    }

    [Fact]
    public async Task AnExpiredCursorIsResetWithAFullSnapshot()
    {
        var test = new Harness();
        test.Provider.Deliver(test.Mailbox, Message("a", "Keep"), Message("b", "Gone while expired"));
        await test.RunAsync();
        test.Provider.RemoveFromInbox(test.Mailbox, "b");
        test.Provider.ExpireCursors(test.Mailbox);

        var outcome = await test.RunAsync();

        var reset = test.Applied[1];
        Assert.Equal((true, true), (reset.IsFullSnapshot, reset.CursorReset));
        Assert.Equal(["a"], reset.Upserts.Select(m => m.Id));
        Assert.Null(test.Provider.InboxReads[^1].Cursor);
        Assert.EndsWith("after a full refresh", Assert.Single(outcome.Result.Summaries).Value);
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [Fact]
    public async Task AFailedRefreshSavesNothingAndKeepsTheLastGoodCursor()
    {
        var test = new Harness();
        test.Provider.Deliver(test.Mailbox, Message("a", "First"));
        await test.RunAsync();
        var good = test.Cursor;

        // The first page of the refresh succeeds and the second fails; nothing from the refresh is applied.
        test.Provider.InboxPageSize = 1;
        test.Provider.Deliver(test.Mailbox, Message("b", "Second"), Message("c", "Third"));
        test.Provider.FailInboxReadAfter(test.Mailbox, 1, AccountProviderFailure.Transient);
        await Assert.ThrowsAsync<TransientJobException>(test.RunAsync);

        Assert.Single(test.Applied);
        Assert.Equal(good, test.Cursor);
        test.AssertFailureRecorded(InboxSyncStatus.Failed, "temporarily unavailable");
        await test.Accounts.DidNotReceiveWithAnyArgs().BumpCacheGenerationAsync(default!, default);
    }

    [Theory]
    [InlineData(nameof(AccountProviderFailure.Throttled), "slow down")]
    [InlineData(nameof(AccountProviderFailure.Transient), "temporarily unavailable")]
    public async Task ProviderFailuresAreRecordedAndRetried(string failure, string message)
    {
        var test = new Harness();
        test.Provider.SetFailure(test.Mailbox, Enum.Parse<AccountProviderFailure>(failure));

        await Assert.ThrowsAsync<TransientJobException>(test.RunAsync);

        Assert.Empty(test.Applied);
        test.AssertFailureRecorded(InboxSyncStatus.Failed, message);
    }

    public static TheoryData<Exception> UnreachableProvider => [new HttpRequestException("Synthetic"), new System.Text.Json.JsonException()];

    [Theory]
    [MemberData(nameof(UnreachableProvider))]
    public async Task AnUnreachableProviderIsATransientFailure(Exception failure)
    {
        var test = new Harness();
        test.Provider.BeforeInboxRead = (_, _) => Task.FromException(failure);

        await Assert.ThrowsAsync<TransientJobException>(test.RunAsync);

        test.AssertFailureRecorded(InboxSyncStatus.Failed, "could not be reached");
    }

    [Fact]
    public async Task ARejectedGrantRequiresReconnectAndMakesCachedContentUnreachable()
    {
        var test = new Harness();
        test.Provider.SetFailure(test.Mailbox, AccountProviderFailure.ReconnectRequired);

        await Assert.ThrowsAsync<JobReconnectException>(test.RunAsync);

        Assert.Empty(test.Applied);
        test.AssertFailureRecorded(InboxSyncStatus.Reconnect, "Reconnect");
        await test.Accounts.Received(1).BumpCacheGenerationAsync(Alias, CancellationToken.None);
        // One refresh was tried before the grant was treated as rejected.
        Assert.Equal(["synthetic-refresh"], test.TokenEndpoint.RefreshTokens);
    }

    [Fact]
    public async Task AMissingConnectionOrProviderRequiresReconnectWithoutReadingMail()
    {
        var removed = new Harness();
        removed.Accounts.GetGrantAsync(Alias, Arg.Any<CancellationToken>()).Returns((AccountGrant?)null);
        await Assert.ThrowsAsync<JobReconnectException>(removed.RunAsync);
        // Before the grant is read, a failure is bound only to the lease.
        Assert.Null(Assert.Single(removed.Fences).GrantRevision);

        var unknown = new Harness(provider: "unknown");
        await Assert.ThrowsAsync<JobReconnectException>(unknown.RunAsync);
        Assert.Empty(unknown.Provider.InboxReads);
    }

    [Fact]
    public async Task AnAccountWithoutTheInboxFeatureRequiresReconnectWithoutReadingMail()
    {
        // A calendar-only grant binds no Inbox feature.
        var test = new Harness(capabilities: ConnectedAccountCapabilities.Calendar);
        test.Provider.Deliver(test.Mailbox, Message("a", "First"));

        await Assert.ThrowsAsync<JobReconnectException>(test.RunAsync);

        Assert.Empty(test.Provider.InboxReads);
        Assert.Empty(test.Applied);
        test.AssertFailureRecorded(InboxSyncStatus.Reconnect, "Reconnect");
        Assert.Equal(test.Grant.Revision, Assert.Single(test.Fences).GrantRevision);
    }

    [Fact]
    public async Task AnAccessTokenThatExpiresMidSyncIsRefreshedOnceAndSaved()
    {
        var test = new Harness();
        test.Provider.InboxPageSize = 1;
        test.Provider.Deliver(test.Mailbox, Message("a", "First"), Message("b", "Second"), Message("c", "Third"));
        // The token was valid when the sync started and expires after the first page.
        test.Provider.BeforeInboxRead = (_, _) =>
        {
            test.Provider.RejectedAccessTokens.Add("synthetic-access");
            return Task.CompletedTask;
        };
        var original = test.Grant;

        await test.RunAsync();

        Assert.Equal(["synthetic-refresh"], test.TokenEndpoint.RefreshTokens);
        Assert.Equal(["synthetic-access", "refreshed-1", "refreshed-1", "refreshed-1"], test.Provider.InboxReads.Select(r => r.AccessToken));
        Assert.Equal(["a", "b", "c"], Assert.Single(test.Applied).Upserts.Select(m => m.Id).Order());
        await test.Accounts.Received(1).SaveRefreshedTokensAsync(original,
            Arg.Is<DelegatedTokens>(t => t.AccessToken == "refreshed-1" && t.RefreshToken == "synthetic-refresh"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ATokenNearExpiryIsRefreshedBeforeTheFirstRead()
    {
        var test = new Harness();
        test.Grant = test.Grant with { Tokens = test.Grant.Tokens with { ExpiresAtUtc = test.Time.GetUtcNow().AddMinutes(3) } };
        await test.RunAsync();
        Assert.Equal("synthetic-access", test.Provider.InboxReads[^1].AccessToken);

        // Within the two-minute margin, the token is refreshed before it is used.
        test.Time.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        await test.RunAsync();
        Assert.Equal("refreshed-1", test.Provider.InboxReads[^1].AccessToken);
    }

    [Fact]
    public async Task ATokenStillRejectedAfterOneRefreshRequiresReconnect()
    {
        var test = new Harness();
        test.Provider.RejectedAccessTokens.UnionWith(["synthetic-access", "refreshed-1"]);

        await Assert.ThrowsAsync<JobReconnectException>(test.RunAsync);

        Assert.Single(test.TokenEndpoint.RefreshTokens);
        test.AssertFailureRecorded(InboxSyncStatus.Reconnect, "Reconnect");
    }

    [Fact]
    public async Task ARejectedRefreshRequiresReconnect()
    {
        var refresher = Substitute.For<IDelegatedTokenRefresher>();
        refresher.RefreshAsync(default!, default!, default!, default, default).ThrowsAsyncForAnyArgs(
            new AccountProviderException(AccountProviderFailure.ReconnectRequired));
        var test = new Harness(tokenRefresher: refresher);
        test.Provider.RejectedAccessTokens.Add("synthetic-access");

        await Assert.ThrowsAsync<JobReconnectException>(test.RunAsync);

        await refresher.ReceivedWithAnyArgs(1).RefreshAsync(default!, default!, default!, default, default);
        await test.Accounts.DidNotReceiveWithAnyArgs().SaveRefreshedTokensAsync(default!, default!, default);
    }

    [Fact]
    public async Task ARefreshRacingAReconnectKeepsTheNewerGrantAndUsesTheRefreshedToken()
    {
        var test = new Harness();
        test.Provider.InboxPageSize = 1;
        test.Provider.Deliver(test.Mailbox, Message("a", "First"), Message("b", "Second"));
        test.Accounts.Configure().SaveRefreshedTokensAsync(default!, default!, default).ReturnsForAnyArgs((AccountGrant?)null);
        test.Provider.RejectedAccessTokens.Add("synthetic-access");

        await test.RunAsync();

        Assert.Equal(["synthetic-access", "refreshed-1", "refreshed-1"], test.Provider.InboxReads.Select(r => r.AccessToken));
    }

    [Fact]
    public async Task ChangesReadWithASupersededGrantAreRetried()
    {
        var test = new Harness();
        test.Provider.Deliver(test.Mailbox, Message("a", "First"));
        test.ApplyResult = InboxWriteResult.ConnectionChanged;

        var failure = await Assert.ThrowsAsync<TransientJobException>(test.RunAsync);

        Assert.Equal("connection_changed", failure.ErrorCode);
        await test.Orchestrator.DidNotReceiveWithAnyArgs().QueueAsync(default, default!, default);
    }

    [Fact]
    public async Task AReconnectFailureFromASupersededGrantStillMakesCachedContentUnreachable()
    {
        var test = new Harness();
        test.Provider.SetFailure(test.Mailbox, AccountProviderFailure.ReconnectRequired);
        test.Inbox.RecordFailureAsync(default, default!, default, default!, default!, default).ReturnsForAnyArgs(false);

        await Assert.ThrowsAsync<JobReconnectException>(test.RunAsync);

        await test.Accounts.Received(1).BumpCacheGenerationAsync(Alias, CancellationToken.None);
    }

    [Fact]
    public async Task ATransientDatabaseFailureWhileSavingIsRetried()
    {
        var test = new Harness();
        test.Provider.Deliver(test.Mailbox, Message("a", "First"));
        test.Inbox.ApplyAsync(default, default!, default!, default!, default)
            .ThrowsAsyncForAnyArgs(new NpgsqlException("Simulated transient failure.", new TimeoutException()));

        var failure = await Assert.ThrowsAsync<TransientJobException>(test.RunAsync);

        Assert.Equal("database_unavailable", failure.ErrorCode);
        test.AssertFailureRecorded(InboxSyncStatus.Failed, "could not save the Inbox right now");
    }

    [Fact]
    public async Task ChangesThatCannotBeSavedAreReportedAndRethrown()
    {
        var test = new Harness();
        test.Provider.Deliver(test.Mailbox, Message("a", "First"));
        var rejected = new DbUpdateException("Synthetic constraint failure.");
        test.Inbox.ApplyAsync(default, default!, default!, default!, default).ThrowsAsyncForAnyArgs(rejected);

        Assert.Same(rejected, await Assert.ThrowsAsync<DbUpdateException>(test.RunAsync));

        test.AssertFailureRecorded(InboxSyncStatus.Failed, "could not save the latest Inbox changes");
    }

    [Fact]
    public async Task AFailureThatCannotBeRecordedStillRetriesTheJob()
    {
        var test = new Harness();
        test.Provider.SetFailure(test.Mailbox, AccountProviderFailure.Transient);
        test.Inbox.RecordFailureAsync(default, default!, default, default!, default!, default)
            .ThrowsAsyncForAnyArgs(new NpgsqlException("Simulated transient failure.", new TimeoutException()));

        await Assert.ThrowsAsync<TransientJobException>(test.RunAsync);
    }

    [Fact]
    public async Task CancellingASyncIsRecordedOnlyIfTheOwnerCancelled()
    {
        var test = new Harness();
        using var cancellation = new CancellationTokenSource();
        test.Provider.BeforeInboxRead = async (_, ct) =>
        {
            await cancellation.CancelAsync();
            await Task.Delay(Timeout.Infinite, ct);
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => test.RunAsync(cancellation.Token));

        Assert.Empty(test.Applied);
        test.AssertFailureRecorded(InboxSyncStatus.Cancelled, "Your saved Inbox was not changed", onlyIfCancelRequested: true);
    }

    [Theory]
    [InlineData(nameof(InboxWriteResult.CancelRequested), true)]
    [InlineData(nameof(InboxWriteResult.LeaseLost), false)]
    public async Task AWriteRefusedForCancellationOrALostLeaseStopsTheAttempt(string result, bool recorded)
    {
        var test = new Harness();
        test.Provider.Deliver(test.Mailbox, Message("a", "First"));
        test.ApplyResult = Enum.Parse<InboxWriteResult>(result);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(test.RunAsync);

        await test.Inbox.Received(recorded ? 1 : 0).RecordFailureAsync(test.Owner, Alias, InboxSyncStatus.Cancelled,
            Arg.Any<string>(), Arg.Any<InboxWriteFence>(), Arg.Any<CancellationToken>(), true);
        await test.Orchestrator.DidNotReceiveWithAnyArgs().QueueAsync(default, default!, default);
    }

    [Fact]
    public async Task ASavedSyncQueuesIndexingOnlyWhenEmbeddingsAreEnabled()
    {
        var disabled = new Harness();
        await disabled.RunAsync();
        await disabled.Orchestrator.DidNotReceiveWithAnyArgs().QueueAsync(default, default!, default);

        var enabled = new Harness(embeddings: true);
        await enabled.RunAsync();
        await enabled.Orchestrator.Received(1).QueueAsync(enabled.Owner, Arg.Is<TabWorkRequest>(r =>
            r.Kind == JobKind.EmbedMessages && r.ConnectionAlias == Alias && r.Id == $"embed:{Alias}:{enabled.Execution.Id:N}"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ABacklogTooLargeForOneSyncReplacesTheCursorWithASnapshot()
    {
        var test = new Harness();
        test.Provider.Deliver(test.Mailbox, Message("a", "First"));
        await test.RunAsync();
        test.Provider.InboxPageSize = 1;
        test.Provider.Deliver(test.Mailbox, Enumerable.Range(0, SyncInboxJobHandler.MaxPages + 1)
            .Select(i => Message($"m{i:D3}", "Backlog")).ToArray());
        // The replacement snapshot fits in larger pages.
        test.Provider.BeforeInboxRead = (request, _) =>
        {
            if (request.Cursor is null)
            {
                test.Provider.InboxPageSize = 500;
            }
            return Task.CompletedTask;
        };

        await test.RunAsync();

        var reset = test.Applied[1];
        Assert.Equal((true, true), (reset.IsFullSnapshot, reset.CursorReset));
        Assert.Equal(SyncInboxJobHandler.MaxPages + 2, reset.Upserts.Count);
    }

    private static InboxMessage Message(string id, string subject) =>
        new(id, $"Sender {id} <{id}@example.test>", subject, Received, false, $"Preview of {subject}");

    private sealed class Harness
    {
        public Harness(string provider = "google", bool embeddings = false, IDelegatedTokenRefresher? tokenRefresher = null,
            ConnectedAccountCapabilities capabilities = ConnectedAccountCapabilities.Mail)
        {
            Mailbox = Provider.Seed(Owner, "alice-subject", "alice@example.test");
            Grant = new AccountGrant(Alias, provider, "alice-subject", Guid.NewGuid(),
                new DelegatedTokens("synthetic-access", "synthetic-refresh", Time.GetUtcNow().AddHours(1), GoogleClientId), [],
                Capabilities: capabilities);
            Accounts.GetGrantAsync(Alias, Arg.Any<CancellationToken>()).Returns(_ => Grant);
            Accounts.SaveRefreshedTokensAsync(Arg.Any<AccountGrant>(), Arg.Any<DelegatedTokens>(), Arg.Any<CancellationToken>())
                .Returns(call => Grant = call.Arg<AccountGrant>() with { Tokens = call.Arg<DelegatedTokens>() });
            Inbox.GetCursorAsync(Owner, Alias, Arg.Any<CancellationToken>()).Returns(_ => Cursor);
            Inbox.ApplyAsync(Owner, Alias, Arg.Any<InboxSyncBatch>(), Arg.Any<InboxWriteFence>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var batch = call.Arg<InboxSyncBatch>();
                    Applied.Add(batch);
                    Fences.Add(call.Arg<InboxWriteFence>());
                    if (ApplyResult != InboxWriteResult.Saved)
                    {
                        return new InboxApplyResult(ApplyResult);
                    }
                    Cursor = batch.Cursor;
                    return new InboxApplyResult(InboxWriteResult.Saved, batch.Upserts.Count, 0, batch.Removed.Count);
                });
            Inbox.RecordFailureAsync(default, default!, default, default!, default!, default).ReturnsForAnyArgs(call =>
            {
                Fences.Add(call.Arg<InboxWriteFence>());
                return true;
            });

            // The real resolver binds the fake's Inbox through the real feature and token source.
            var services = new ServiceCollection().AddOptions()
                .AddSingleton<ConnectedAccountScopes>()
                .AddKeyedSingleton<IAccountProvider>("google", new FakeAccountProvider(Provider))
                .AddSingleton(TestUsers.User(Owner))
                .BuildServiceProvider();
            var http = Substitute.For<IHttpClientFactory>();
            http.CreateClient(SyncInboxJobHandler.HttpClientName).Returns(_ => new HttpClient(TokenEndpoint, disposeHandler: false));
            var settings = new ConnectedAccountSettings(key => key switch
            {
                "GOOGLE_CLIENT_ID" => GoogleClientId,
                "GOOGLE_CLIENT_SECRET" => "synthetic-secret",
                "TAYOS_CONNECTED_ACCOUNTS_ORIGIN" => "https://tayos.example.test",
                _ => null
            });
            List<JobHandlerRegistration> handlers = embeddings
                ? [JobHandlerRegistration.For<DashboardJobPayload>(JobKind.EmbedMessages, replaySafe: true)]
                : [];
            var binder = new ConnectedAccountResolver(Accounts, settings, services.GetRequiredService<ConnectedAccountScopes>(),
                tokenRefresher ?? new DelegatedTokenRefresher(), http, services, Time, Substitute.For<IOwnerChanges>(),
                NullLogger<ConnectedAccountResolver>.Instance);
            Handler = new SyncInboxJobHandler(Accounts, binder, Inbox, Orchestrator, handlers, NullLogger<SyncInboxJobHandler>.Instance);
            Execution = new JobExecution(new JobSnapshot
            {
                Id = Guid.NewGuid(), OwnerId = Owner, Kind = JobKind.SyncInbox, ConnectionAlias = Alias, LeaseToken = Guid.NewGuid()
            }, queue: null!);
        }

        public Guid Owner { get; } = Guid.NewGuid();
        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero));
        public FakeMailProvider Provider { get; } = new();
        public FakeTokenEndpoint TokenEndpoint { get; } = new();
        public ProviderAccountKey Mailbox { get; }
        public AccountGrant Grant { get; set; }
        public string? Cursor { get; private set; }
        public InboxWriteResult ApplyResult { get; set; } = InboxWriteResult.Saved;
        public IConnectedAccountStore Accounts { get; } = Substitute.For<IConnectedAccountStore>();
        public IInboxStore Inbox { get; } = Substitute.For<IInboxStore>();
        public IAgentOrchestratorService Orchestrator { get; } = Substitute.For<IAgentOrchestratorService>();
        public List<InboxSyncBatch> Applied { get; } = [];
        public List<InboxWriteFence> Fences { get; } = [];
        public SyncInboxJobHandler Handler { get; }
        public JobExecution Execution { get; }

        public Task<JobOutcome> RunAsync() => RunAsync(default);

        public Task<JobOutcome> RunAsync(CancellationToken ct) => Handler.RunAsync(Payload, Execution, ct);

        public void AssertFailureRecorded(InboxSyncStatus status, string message, bool onlyIfCancelRequested = false) =>
            Inbox.Received(1).RecordFailureAsync(Owner, Alias, status, Arg.Is<string>(m => m.Contains(message, StringComparison.Ordinal)),
                Arg.Is<InboxWriteFence>(f => f.Lease == Execution.Lease), CancellationToken.None, onlyIfCancelRequested);
    }
}
