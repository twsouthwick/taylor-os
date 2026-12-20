using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class ConnectedAccountStoreTests(PostgresFixture postgres)
{
    [PostgresTheory]
    [InlineData("graph")]
    [InlineData("google")]
    public async Task ReconnectOnlyUpdatesMatchingIdentityAndClearsThatConnectionsPreviews(string provider)
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var clock = new FakeTimeProvider();
        var factory = database.CreateContextFactory();
        var users = new AppUserStore(factory, clock);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var contexts = new OwnerContexts(factory);
        var changes = new OwnerChanges(clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<OwnerChanges>.Instance);
        var protection = new EphemeralDataProtectionProvider();
        ConnectedAccountStore store(Guid owner) => new(contexts.For(owner), new TestCurrentUser(owner), protection, clock, changes);
        MailboxOperationService operations(Guid owner) => new(contexts.For(owner), CurrentUserScope.ForTest(owner), clock);
        var firstProfile = new ProviderAccount("first-subject", "same-label@example.test");
        var secondProfile = firstProfile with { Id = "second-subject" };
        var initial = new DelegatedTokens("synthetic-access", "synthetic-refresh", clock.GetUtcNow().AddHours(1), "client");
        var updated = initial with { RefreshToken = "synthetic-updated-refresh" };
        Assert.Equal("connected", await store(alice).SaveAsync(provider, null, firstProfile, initial, default));
        Assert.Equal("connected", await store(alice).SaveAsync(provider, null, secondProfile, initial, default));
        Assert.Equal("connected", await store(bob).SaveAsync(provider, null, firstProfile, initial, default));
        Assert.Equal("already-connected", await store(alice).SaveAsync(provider, null, firstProfile, updated, default));
        await using var aliceDb = contexts.CreateDbContext(alice);
        var first = await aliceDb.ConnectedAccounts.AsNoTracking().SingleAsync(a => a.ProviderAccountId == firstProfile.Id);
        var second = await aliceDb.ConnectedAccounts.AsNoTracking().SingleAsync(a => a.ProviderAccountId == secondProfile.Id);
        var bobs = Assert.Single(await store(bob).ListAsync(default));
        Assert.NotEqual(first.ConnectionId, second.ConnectionId);
        Assert.NotEqual(first.ConnectionId, bobs.Id);
        Assert.DoesNotContain(initial.AccessToken, Encoding.UTF8.GetString(first.ProtectedTokens), StringComparison.Ordinal);
        var grant = Assert.IsType<AccountGrant>(await store(alice).GetGrantAsync(first.ConnectionId, default));
        Assert.Equal(initial, grant.Tokens);
        Assert.Equal(firstProfile.DisplayName, grant.DisplayName);
        Assert.Throws<CryptographicException>(() => store(alice).TokenProtector(bob, provider, firstProfile.Id).Unprotect(first.ProtectedTokens));
        Assert.Throws<CryptographicException>(() => store(alice).TokenProtector(alice, provider, secondProfile.Id).Unprotect(first.ProtectedTokens));
        var otherProvider = provider == "google" ? "graph" : "google";
        Assert.Throws<CryptographicException>(() => store(alice).TokenProtector(alice, otherProvider, firstProfile.Id).Unprotect(first.ProtectedTokens));
        Assert.Null(await store(bob).GetGrantAsync(first.ConnectionId, default));
        Assert.Null(await store(bob).GetReconnectTargetAsync(provider, first.ConnectionId, default));
        Assert.Null(await store(bob).RemoveAsync(first.ConnectionId, default));

        var preview = await SeedPreviewAsync(alice, first.ConnectionId);
        var secondPreview = await SeedPreviewAsync(alice, second.ConnectionId);
        var bobsPreview = await SeedPreviewAsync(bob, bobs.Id);
        var target = Assert.IsType<ReconnectTarget>(await store(alice).GetReconnectTargetAsync(provider, first.ConnectionId, default));
        Assert.Equal("account-mismatch", await store(alice).SaveAsync(provider, target, secondProfile, updated, default));
        Assert.Equal(initial, Assert.IsType<AccountGrant>(await store(alice).GetGrantAsync(first.ConnectionId, default)).Tokens);
        await AssertPreviewAsync(alice, preview, exists: true);

        Assert.Equal("reconnected", await store(alice).SaveAsync(provider, target, firstProfile, updated, default));
        Assert.Equal("connection-changed", await store(alice).SaveAsync(provider, target, firstProfile, initial, default));
        Assert.Equal(updated, Assert.IsType<AccountGrant>(await store(alice).GetGrantAsync(first.ConnectionId, default)).Tokens);
        await AssertPreviewAsync(alice, preview, exists: false);
        await AssertPreviewAsync(alice, secondPreview, exists: true);
        await AssertPreviewAsync(bob, bobsPreview, exists: true);
        var currentUser = new TestCurrentUser(alice);
        var jobSignals = new JobSignals();
        var jobCache = new ProtectedCache(new EphemeralDataProtectionProvider());
        var queue = new PostgresJobQueue(new UserDbContextFactory(currentUser, contexts.Factory), currentUser, jobSignals, jobCache, changes, registrations: TestJobRegistrations.Platform);
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.EnqueueAsync(
            new TabWorkRequest("stale-preview", "mail", "confirm", Kind: MailJobKinds.ApplyCleanupPlan, PreviewJobId: preview.Job),
            replaySafe: true, default));

        var toRemove = await SeedPreviewAsync(alice, first.ConnectionId);
        Assert.Equal(provider, await store(alice).RemoveAsync(first.ConnectionId, default));
        Assert.False(await aliceDb.ConnectedAccounts.AnyAsync(a => a.ConnectionId == first.ConnectionId));
        Assert.False(await aliceDb.AccountConnections.AnyAsync(a => a.Alias == first.ConnectionId));
        await AssertPreviewAsync(alice, toRemove, exists: false);
        await AssertPreviewAsync(alice, secondPreview, exists: true);
        await AssertPreviewAsync(bob, bobsPreview, exists: true);

        async Task<(Guid Job, string Prepared)> SeedPreviewAsync(Guid ownerId, string connectionId)
        {
            var prepared = PreparedId(await operations(ownerId).PrepareReviewAsync(connectionId, "Inbox", 1));
            await using var db = contexts.CreateDbContext(ownerId);
            var now = clock.GetUtcNow();
            var job = Guid.NewGuid();
            db.Jobs.Add(new Job
            {
                Id = job, ExecutionId = job, OwnerId = ownerId, ConnectionAlias = connectionId, Lane = connectionId,
                Kind = MailJobKinds.BuildCleanupPreview, IdempotencyKey = prepared, Status = WorkItemStatus.Completed,
                Payload = "{}", CreatedAt = now, AvailableAt = now, UpdatedAt = now, CompletedAt = now
            });
            await db.SaveChangesAsync();
            return (job, prepared);
        }

        async Task AssertPreviewAsync(Guid ownerId, (Guid Job, string Prepared) previewId, bool exists)
        {
            await using var db = contexts.CreateDbContext(ownerId);
            Assert.Equal(exists, await db.Jobs.AnyAsync(j => j.Id == previewId.Job));
            Assert.Equal(exists, await db.PreparedMailboxOperations.AnyAsync(o => o.OperationId == previewId.Prepared));
        }
    }

    [PostgresFact]
    public async Task PreviewBoundToAnEarlierConnectionRevisionCannotBeConfirmed()
    {
        await using var test = await PreviewRace.CreateAsync(postgres);
        var operations = test.Operations;
        var stale = PreparedId(await operations.PrepareReviewAsync(test.ConnectionId, "Inbox", 1));
        var current = PreparedId(await operations.PrepareReviewAsync(test.ConnectionId, "Inbox", 1));

        // Simulate reconnect cleanup missing a preview so only the revision check can reject it.
        await using (var db = test.Contexts.CreateDbContext(test.Owner))
        {
            await db.ConnectedAccounts.ExecuteUpdateAsync(set => set.SetProperty(a => a.Revision, Guid.NewGuid()));
            await db.PreparedMailboxOperations.Where(o => o.OperationId == current)
                .ExecuteUpdateAsync(set => set.SetProperty(o => o.ConnectionRevision,
                    db.ConnectedAccounts.Select(a => (Guid?)a.Revision).Single()));
        }

        Assert.Equal("stale-connection", await test.ConfirmAsync(stale));
        Assert.Equal("not-found", await test.ConfirmAsync(stale));
        Assert.Equal("confirmed", await test.ConfirmAsync(current));
    }

    [PostgresFact]
    public async Task PreviewRacingReconnectCannotBeConfirmedAfterIt()
    {
        await using var test = await PreviewRace.CreateAsync(postgres);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var target = await test.Store.GetReconnectTargetAsync("google", test.ConnectionId, ct);
        Assert.NotNull(target);
        var paused = new PauseInsertInterceptor();
        var racing = new MailboxOperationService(new OwnerContexts(test.Database.CreateContextFactory(paused)).For(test.Owner),
            CurrentUserScope.ForTest(test.Owner), test.Clock);
        var prepare = Task.Run(async () => PreparedId(await racing.PrepareReviewAsync(test.ConnectionId, "Inbox", 1)));
        Task<string>? reconnect = null;
        try
        {
            var preparingBackend = await paused.Reached.Task.WaitAsync(ct);
            reconnect = test.Store.SaveAsync("google", target, test.Profile, test.Tokens, ct);
            await using var observer = new NpgsqlConnection(test.Database.ConnectionString);
            await observer.OpenAsync(ct);
            await using var command = new NpgsqlCommand("""
                SELECT EXISTS (SELECT 1 FROM pg_stat_activity
                    WHERE datname = current_database() AND @preparer = ANY(pg_blocking_pids(pid)))
                """, observer);
            command.Parameters.AddWithValue("preparer", preparingBackend);
            while (await command.ExecuteScalarAsync(ct) is false)
            {
                Assert.False(reconnect.IsCompleted, "Reconnect finished without waiting for the preview's owner lock.");
                await Task.Delay(TimeSpan.FromMilliseconds(20), ct);
            }
        }
        finally
        {
            paused.Release.TrySetResult();
            await Task.WhenAll(prepare, reconnect ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(30));
        }

        Assert.Equal("reconnected", await reconnect!);
        var operations = test.Operations;
        Assert.NotEqual("confirmed", await test.ConfirmAsync(await prepare));
        Assert.Equal("confirmed", await test.ConfirmAsync(
            PreparedId(await operations.PrepareReviewAsync(test.ConnectionId, "Inbox", 1))));
    }

    private static string PreparedId(string preview)
    {
        using var json = JsonDocument.Parse(preview);
        return json.RootElement.GetProperty("operationId").GetString()!;
    }

    private sealed class PreviewRace(PostgresTestDatabase database, OwnerContexts contexts, ConnectedAccountStore store,
        Guid owner, string connectionId, TimeProvider clock, ProviderAccount profile, DelegatedTokens tokens) : IAsyncDisposable
    {
        public PostgresTestDatabase Database => database;
        public OwnerContexts Contexts => contexts;
        public ConnectedAccountStore Store => store;
        public Guid Owner => owner;
        public string ConnectionId => connectionId;
        public TimeProvider Clock => clock;
        public ProviderAccount Profile => profile;
        public DelegatedTokens Tokens => tokens;

        public static async Task<PreviewRace> CreateAsync(PostgresFixture postgres)
        {
            var database = await postgres.CreateAppMigratedAsync();
            try
            {
                var time = new FakeTimeProvider();
                var factory = database.CreateContextFactory();
                var owner = await new AppUserStore(factory, time).ResolveAsync("https://login.example.test", "alice", null, default);
                var contexts = new OwnerContexts(factory);
                var store = new ConnectedAccountStore(contexts.For(owner), new TestCurrentUser(owner), new EphemeralDataProtectionProvider(), time,
                    new OwnerChanges(time, Microsoft.Extensions.Logging.Abstractions.NullLogger<OwnerChanges>.Instance));
                var profile = new ProviderAccount("synthetic-subject", "synthetic@example.test");
                var tokens = new DelegatedTokens("synthetic-access", "synthetic-refresh", time.GetUtcNow().AddHours(1), "client");
                Assert.Equal("connected", await store.SaveAsync("google", null, profile, tokens, default));
                var connection = Assert.Single(await store.ListAsync(default));
                return new PreviewRace(database, contexts, store, owner, connection.Id, time, profile, tokens);
            }
            catch
            {
                await database.DisposeAsync();
                throw;
            }
        }

        public MailboxOperationService Operations => new(contexts.For(owner), CurrentUserScope.ForTest(owner), clock);

        public async Task<string> ConfirmAsync(string operationId)
        {
            using var result = JsonDocument.Parse(await Operations.ConfirmReviewAsync(operationId, connectionId, dryRun: false));
            return result.RootElement.GetProperty("status").GetString()!;
        }

        public ValueTask DisposeAsync() => database.DisposeAsync();
    }

    private sealed class PauseInsertInterceptor : DbCommandInterceptor
    {
        public TaskCompletionSource<int> Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO prepared_mailbox_operations", StringComparison.Ordinal)
                && Reached.TrySetResult(((NpgsqlConnection)command.Connection!).ProcessID))
            {
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }

            return result;
        }
    }
}
