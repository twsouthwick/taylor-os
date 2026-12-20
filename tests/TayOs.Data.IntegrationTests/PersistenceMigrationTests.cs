using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class PersistenceMigrationTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task FreshMigrationScopesReadsAndWritesToTheOwner()
    {
        await using var testDatabase = await postgres.CreateEmptyAsync();
        var dbFactory = testDatabase.CreateContextFactory();
        await PostgresTestDatabase.ApplyMigrationsAsync(dbFactory);

        var ownerA = Guid.NewGuid();
        var ownerB = Guid.NewGuid();
        var scopedFactory = new OwnerContexts(dbFactory);
        await AddOwnerAndStateAsync(scopedFactory, ownerA, "same-alias", "same-operation", "owner-a");
        await AddOwnerAndStateAsync(scopedFactory, ownerB, "same-alias", "same-operation", "owner-b");

        var selectionStore = new MailboxSelectionStore(new UserDbContextFactory(new TestCurrentUser(ownerA), scopedFactory.Factory));
        await selectionStore.SaveAsync(new MailboxSelectionState
        {
            SelectedAlias = "new-alias",
            UpdatedAtUtc = DateTimeOffset.UtcNow
        }, default);
        Assert.Equal("new-alias", (await selectionStore.LoadAsync(default)).SelectedAlias);
        Assert.Equal("same-alias", (await new MailboxSelectionStore(new UserDbContextFactory(new TestCurrentUser(ownerB), scopedFactory.Factory)).LoadAsync(default)).SelectedAlias);

        MailboxOperationService operationService(Guid owner) => new(scopedFactory.For(owner), CurrentUserScope.ForTest(owner), TimeProvider.System);
        Assert.Contains(
            "\"status\":\"canceled\"",
            await operationService(ownerA).CancelOperationAsync("same-operation"),
            StringComparison.Ordinal);

        await using (var ownerContext = await scopedFactory.CreateDbContextAsync(ownerA))
        {
            Assert.Equal("owner-a", await ownerContext.AccountConnections
                .Where(account => account.Alias == "same-alias")
                .Select(account => account.DisplayName)
                .SingleAsync());
            Assert.Equal(PreparedOperationStatus.Canceled,
                await ownerContext.PreparedMailboxOperations.Select(operation => operation.Status).SingleAsync());
        }

        await using (var ownerContext = await scopedFactory.CreateDbContextAsync(ownerB))
        {
            Assert.Equal("owner-b", await ownerContext.AccountConnections.Select(account => account.DisplayName).SingleAsync());
            Assert.Equal(PreparedOperationStatus.Prepared,
                await ownerContext.PreparedMailboxOperations.Select(operation => operation.Status).SingleAsync());
        }

        await using (var ownerContext = await scopedFactory.CreateDbContextAsync(ownerA))
        {
            ownerContext.PreparedMailboxOperations.Add(new PreparedMailboxOperationRecord
            {
                OwnerId = ownerA,
                OperationId = "expired-operation",
                Type = MailboxOperationType.Review,
                MailboxAlias = "same-alias",
                Folder = "Inbox",
                MessageIds = [],
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
                Summary = "expired synthetic operation",
                CreatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-6)
            });
            await ownerContext.SaveChangesAsync();
        }

        Assert.Contains("\"status\":\"expired\"",
            await operationService(ownerA).ConfirmReviewAsync("expired-operation", "same-alias", dryRun: false));
        await new DatabaseRetentionStore(dbFactory, TimeProvider.System).PruneAsync(default);
        await using (var ownerContext = await scopedFactory.CreateDbContextAsync(ownerA))
        {
            Assert.DoesNotContain(await ownerContext.PreparedMailboxOperations.ToListAsync(),
                operation => operation.OperationId == "expired-operation");
        }

        await using var firstOperationUpdate = await scopedFactory.CreateDbContextAsync(ownerB);
        await using var concurrentOperationUpdate = await scopedFactory.CreateDbContextAsync(ownerB);
        var firstOperation = await firstOperationUpdate.PreparedMailboxOperations.SingleAsync();
        var concurrentOperation = await concurrentOperationUpdate.PreparedMailboxOperations.SingleAsync();
        firstOperation.Status = PreparedOperationStatus.Expired;
        await firstOperationUpdate.SaveChangesAsync();
        concurrentOperation.Status = PreparedOperationStatus.Canceled;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => concurrentOperationUpdate.SaveChangesAsync());

        await using (var unscopedContext = dbFactory.CreateDbContext())
        {
            Assert.Empty(await unscopedContext.AccountConnections.ToListAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => unscopedContext.SaveChangesAsync());
            unscopedContext.AccountConnections.Add(new AccountConnection { Alias = "unscoped" });
            await Assert.ThrowsAsync<InvalidOperationException>(() => unscopedContext.SaveChangesAsync());
        }

        await using (var wrongOwnerContext = await scopedFactory.CreateDbContextAsync(ownerA))
        {
            wrongOwnerContext.AccountConnections.Add(new AccountConnection
            {
                OwnerId = ownerB,
                Alias = "cross-owner-write",
                CreatedAtUtc = DateTimeOffset.UtcNow
            });
            await Assert.ThrowsAsync<InvalidOperationException>(() => wrongOwnerContext.SaveChangesAsync());
        }

        await using var firstUpdate = await scopedFactory.CreateDbContextAsync(ownerA);
        await using var concurrentUpdate = await scopedFactory.CreateDbContextAsync(ownerA);
        var firstAccount = await firstUpdate.AccountConnections.SingleAsync(account => account.Alias == "same-alias");
        var concurrentAccount = await concurrentUpdate.AccountConnections.SingleAsync(account => account.Alias == "same-alias");
        firstAccount.Provider = "first";
        await firstUpdate.SaveChangesAsync();
        concurrentAccount.Provider = "stale";
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => concurrentUpdate.SaveChangesAsync());

        await using (var ownerContext = await scopedFactory.CreateDbContextAsync(ownerA))
        {
            ownerContext.Owners.Remove(await ownerContext.Owners.SingleAsync());
            await ownerContext.SaveChangesAsync();
            Assert.Empty(await ownerContext.AccountConnections.ToListAsync());
            Assert.Empty(await ownerContext.PreparedMailboxOperations.ToListAsync());
        }

        await PostgresTestDatabase.ApplyMigrationsAsync(dbFactory);
        await using var migratedContext = dbFactory.CreateDbContext();
        Assert.Empty(await migratedContext.Database.GetPendingMigrationsAsync());
    }

    [PostgresFact]
    public async Task RemovingMailboxRevokesOnlyItsPreparedOperations()
    {
        await using var testDatabase = await postgres.CreateAppMigratedAsync();
        var dbFactory = testDatabase.CreateContextFactory();

        var ownerA = Guid.NewGuid();
        var ownerB = Guid.NewGuid();
        var scopedFactory = new OwnerContexts(dbFactory);
        const string alias = "same-alias";
        const string operationId = "same-operation";
        await AddOwnerAndStateAsync(scopedFactory, ownerA, alias, operationId, "owner-a");
        await AddOwnerAndStateAsync(scopedFactory, ownerB, alias, operationId, "owner-b");

        MailboxOperationService operations(Guid owner) => new(scopedFactory.For(owner), CurrentUserScope.ForTest(owner), TimeProvider.System);
        Assert.Contains("\"status\":\"confirmed-dry-run\"",
            await operations(ownerA).ConfirmReviewAsync(operationId, alias, dryRun: true));

        await using (var db = await scopedFactory.CreateDbContextAsync(ownerA))
        {
            Assert.Equal(1, await db.AccountConnections.Where(account => account.Alias == alias).ExecuteDeleteAsync());
            Assert.Empty(await db.PreparedMailboxOperations.ToListAsync());
        }

        Assert.Contains("\"status\":\"not-found\"",
            await operations(ownerA).ConfirmReviewAsync(operationId, alias, dryRun: false));
        Assert.Contains("\"status\":\"mailbox-not-found\"", await operations(ownerA).PrepareReviewAsync(alias, "Inbox", 0));
        Assert.Contains("\"status\":\"confirmed-dry-run\"",
            await operations(ownerB).ConfirmReviewAsync(operationId, alias, dryRun: true));
    }

    [PostgresFact]
    public async Task ProtectedPayloadsAndOwnerStateSurviveRestartWithThePersistedKeyRing()
    {
        await using var testDatabase = await postgres.CreateAppMigratedAsync();
        var dbFactory = testDatabase.CreateContextFactory();

        const string issuer = "https://identity.example.test";
        const string alias = "personal";
        const string messageId = "synthetic-message";
        const string preview = "synthetic snippet";
        const string rationale = "synthetic classification rationale";
        const string cursor = "synthetic-provider-cursor";
        const string summary = "synthetic job summary";
        var users = new AppUserStore(dbFactory, TimeProvider.System);
        var alice = await users.ResolveAsync(issuer, "alice", null, default);
        var bob = await users.ResolveAsync(issuer, "bob", null, default);
        var contexts = new OwnerContexts(dbFactory);
        var time = DateTimeOffset.UtcNow;
        var selections = new MailboxSelectionStore(new UserDbContextFactory(new TestCurrentUser(alice), contexts.Factory));
        var bobsSelections = new MailboxSelectionStore(new UserDbContextFactory(new TestCurrentUser(bob), contexts.Factory));
        await selections.SaveAsync(new MailboxSelectionState { SelectedAlias = alias, Provider = "personal", UpdatedAtUtc = time }, default);
        await selections.SaveAsync(new MailboxSelectionState { SelectedAlias = "workiq", Provider = "workiq", UpdatedAtUtc = time }, default);
        await selections.SaveAsync(new MailboxSelectionState { SelectedAlias = alias, Provider = "personal", UpdatedAtUtc = time }, default);
        await bobsSelections.SaveAsync(new MailboxSelectionState { SelectedAlias = "workiq", Provider = "workiq", UpdatedAtUtc = time }, default);
        using var prepared = JsonDocument.Parse(
            await new MailboxOperationService(contexts.For(alice), CurrentUserScope.ForTest(alice), TimeProvider.System).PrepareReviewAsync(alias, "Inbox", 0));
        var operation = prepared.RootElement.GetProperty("operationId").GetString()!;

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Taylor OS synthetic test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        var password = Guid.NewGuid().ToString("N");
        var directory = Directory.CreateTempSubdirectory("tayos-test-cert-");
        var certificatePath = Path.Combine(directory.FullName, "synthetic.pfx");
        try
        {
            await File.WriteAllBytesAsync(certificatePath, certificate.Export(X509ContentType.Pkcs12, password));
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataProtection:CertificatePath"] = certificatePath,
                ["DataProtection:CertificatePassword"] = password
            }).Build();

            var jobId = Guid.NewGuid();
            using (var first = CreateDataProtectionProvider(dbFactory, configuration))
            {
                var firstCache = first.GetRequiredService<ProtectedCache>();
                await using var before = contexts.CreateDbContext(alice);
                before.InboxSyncStates.Add(new InboxSyncState
                {
                    OwnerId = alice, MailboxAlias = alias, Cursor = firstCache.ForMailbox(alice, alias, "cursor").Protect(cursor),
                    Status = InboxSyncStatus.Succeeded, LastSuccessAtUtc = time, LastAttemptAtUtc = time
                });
                before.Jobs.Add(new Job
                {
                    Id = jobId, ExecutionId = jobId, OwnerId = alice, Lane = alias, ConnectionAlias = alias,
                    Kind = MailJobKinds.SummarizeMessages, IdempotencyKey = "synthetic:summary", Status = WorkItemStatus.Completed,
                    Payload = JsonSerializer.Serialize(new DashboardJobPayload("mail", "Summarize", null)),
                    Result = firstCache.SealJobResult(alice, jobId,
                        JsonSerializer.Serialize(new JobResult([new("synthetic", "Summary", summary, null, "mail")], [], 1, 0))),
                    CreatedAt = time, UpdatedAt = time, AvailableAt = time, CompletedAt = time
                });
                await before.SaveChangesAsync();
                var sealedPreview = firstCache.ForMailbox(alice, alias, "preview", messageId).Protect(preview);
                var sealedRationale = firstCache.ForMailbox(alice, alias, "rationale", messageId).Protect(rationale);
                await before.Database.ExecuteSqlAsync($"""
                    INSERT INTO inbox_messages ("OwnerId", "MailboxAlias", "ProviderMessageId", "Sender", "SenderKey", "Subject",
                        "Preview", "ReceivedAtUtc", "FirstSeenAtUtc", "UpdatedAtUtc", "IsRead", "ContentVersion", "TriageStale",
                        "Attention", "Suggestion", "ClassificationRationale", "ClassifiedAtUtc")
                    VALUES ({alice}, {alias}, {messageId}, 'sender@example.test', 'sender@example.test', 'Synthetic mail',
                        {sealedPreview}, {time}, {time}, {time}, false, 0, false, 'Reply', 'Keep', {sealedRationale}, {time})
                    """);
            }

            var key = Assert.Single(new PostgresXmlRepository(dbFactory).GetAllElements());
            Assert.Contains(key.Descendants(), element => element.Name.LocalName == "encryptedSecret");
            Assert.DoesNotContain(key.Descendants(), element => element.Name.LocalName == "masterKey");

            await using var db = contexts.CreateDbContext(alice);
            var storedMessage = await db.InboxMessages.SingleAsync(m => m.ProviderMessageId == messageId);
            Assert.DoesNotContain(preview, storedMessage.Preview);
            Assert.DoesNotContain(rationale, storedMessage.ClassificationRationale);
            Assert.DoesNotContain(cursor, (await db.InboxSyncStates.SingleAsync()).Cursor);
            Assert.DoesNotContain(summary, (await db.Jobs.SingleAsync()).Result);

            var restartedFactory = testDatabase.CreateContextFactory();
            var restartedContexts = new OwnerContexts(restartedFactory);
            using var second = CreateDataProtectionProvider(restartedFactory, configuration);
            await PostgresTestDatabase.ApplyMigrationsAsync(restartedFactory);
            var cache = second.GetRequiredService<ProtectedCache>();
            Assert.Throws<CryptographicException>(() => cache.ForMailbox(bob, alias, "preview", messageId).Unprotect(storedMessage.Preview!));
            Assert.Throws<CryptographicException>(() => cache.ForMailbox(alice, alias, "preview", "different-message").Unprotect(storedMessage.Preview!));

            var signedInAgain = await new AppUserStore(restartedFactory, TimeProvider.System).ResolveAsync(issuer, "alice", "new@example.test", default);
            Assert.Equal(alice, signedInAgain);
            var currentUser = new TestCurrentUser(signedInAgain);
            var currentContexts = new UserDbContextFactory(currentUser, restartedContexts.Factory);
            var bobsUser = new TestCurrentUser(bob);
            var bobsContexts = new UserDbContextFactory(bobsUser, restartedContexts.Factory);
            var restoredSelection = await new MailboxSelectionStore(currentContexts).LoadAsync(default);
            Assert.Equal((alias, "personal"), (restoredSelection.SelectedAlias, restoredSelection.Provider));
            Assert.Equal("workiq", (await new MailboxSelectionStore(bobsContexts).LoadAsync(default)).SelectedAlias);

            var changes = new OwnerChanges(TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<OwnerChanges>.Instance);
            var inbox = new InboxStore(currentContexts, TimeProvider.System, cache, changes, currentUser);
            Assert.Equal(cursor, await inbox.GetCursorAsync(alias, default));
            var bodies = (await inbox.ReadMessagesAsync(alias, 500, default)).ToDictionary(m => m.Id.Split(':', 3)[2], m => m.Body);
            Assert.Equal(preview, bodies[messageId]);
            var saved = Assert.Single((await inbox.GetOverviewAsync(default)).Messages, m => m.MessageId == messageId);
            Assert.Equal((MailCategory.Reply, MailSuggestion.Keep, rationale), (saved.Attention, saved.Suggestion, saved.Rationale));
            var bobsInbox = new InboxStore(bobsContexts, TimeProvider.System, cache, changes, bobsUser);
            Assert.Empty((await bobsInbox.GetOverviewAsync(default)).Messages);
            Assert.Null(await bobsInbox.GetCursorAsync(alias, default));
            var queue = new PostgresJobQueue(currentContexts, currentUser, new JobSignals(), cache, changes);
            var job = Assert.IsType<JobSnapshot>(await queue.GetAsync(jobId, default));
            Assert.Equal(summary, Assert.Single(queue.ReadResult(job)!.Summaries).Value);
            Assert.Null(await new PostgresJobQueue(bobsContexts, bobsUser, new JobSignals(), cache, changes).GetAsync(jobId, default));

            MailboxOperationService operations(Guid owner) => new(restartedContexts.For(owner), CurrentUserScope.ForTest(owner), TimeProvider.System);
            Assert.Contains("\"status\":\"not-found\"", await operations(bob).ConfirmReviewAsync(operation, alias, false));
            Assert.Contains("\"status\":\"confirmed\"", await operations(signedInAgain).ConfirmReviewAsync(operation, alias, false));
            Assert.Contains("\"status\":\"not-found\"", await operations(signedInAgain).ConfirmReviewAsync(operation, alias, false));
        }
        finally
        {
            File.Delete(certificatePath);
            directory.Delete();
        }
    }

    [PostgresFact]
    public async Task ConcurrentMigratorsTakeTurnsOnTheDatabaseLock()
    {
        await using var testDatabase = await postgres.CreateEmptyAsync();
        var dbFactory = testDatabase.CreateContextFactory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var cancellationToken = timeout.Token;
        var contribution = new OverlapRecorder();
        ServiceProvider Instance()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(dbFactory);
            services.AddSingleton<IDatabaseMigration>(contribution);
            services.AddDatabaseMigrator();
            return services.BuildServiceProvider();
        }

        await using var first = Instance();
        await using var second = Instance();
        Task Start(ServiceProvider instance) =>
            instance.GetServices<IHostedService>().OfType<DatabaseMigrator>().Single().StartingAsync(cancellationToken);

        Task runs;
        await using (await new PostgresDatabaseMigrationLock(dbFactory).AcquireAsync(cancellationToken))
        {
            runs = Task.WhenAll(Start(first), Start(second));
            await using var connection = new NpgsqlConnection(testDatabase.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var waiting = new NpgsqlCommand(
                "SELECT count(*) FROM pg_catalog.pg_locks WHERE locktype = 'advisory' AND NOT granted", connection);
            while (!runs.IsCompleted && !Equals(2L, await waiting.ExecuteScalarAsync(cancellationToken)))
            {
                await Task.Delay(20, cancellationToken);
            }

            Assert.False(runs.IsCompleted, "Both migrators must wait for the lock.");
            Assert.Equal(0, contribution.Runs);
            await using var db = dbFactory.CreateDbContext();
            Assert.NotEmpty(await db.Database.GetPendingMigrationsAsync(cancellationToken));
        }

        await runs;
        Assert.Equal(2, contribution.Runs);
        Assert.Equal(1, contribution.MostAtOnce);
        await using var migrated = dbFactory.CreateDbContext();
        Assert.Empty(await migrated.Database.GetPendingMigrationsAsync(cancellationToken));
    }

    private sealed class OverlapRecorder : IDatabaseMigration
    {
        private int _active;
        private int _runs;
        private int _mostAtOnce;

        public string Name => "synthetic";

        public IReadOnlyCollection<string> DependsOn => [];

        public int Runs => _runs;

        public int MostAtOnce => _mostAtOnce;

        public async ValueTask<DbContext> CreateContextAsync(CancellationToken cancellationToken)
        {
            var active = Interlocked.Increment(ref _active);
            int most;
            while ((most = _mostAtOnce) < active && Interlocked.CompareExchange(ref _mostAtOnce, active, most) != most)
            {
            }

            await Task.Delay(100, cancellationToken);
            Interlocked.Decrement(ref _active);
            Interlocked.Increment(ref _runs);
            return new DbContext(new DbContextOptionsBuilder().UseNpgsql("Host=127.0.0.1;Database=unused").Options);
        }
    }

    [PostgresFact]
    public async Task PreparedOperationsExpireFiveMinutesAfterTheInjectedClock()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var contexts = new OwnerContexts(factory);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero));
        var owner = await new AppUserStore(factory, time).ResolveAsync("https://login.example.test", "alice", null, default);
        await new MailboxSelectionStore(new UserDbContextFactory(new TestCurrentUser(owner), contexts.Factory))
            .SaveAsync(new MailboxSelectionState { SelectedAlias = "workiq", UpdatedAtUtc = time.GetUtcNow() }, default);
        MailboxOperationService operations(Guid owner) => new(contexts.For(owner), CurrentUserScope.ForTest(owner), time);

        using var prepared = JsonDocument.Parse(await operations(owner).PrepareReviewAsync("workiq", "Inbox", 1));
        var operationId = prepared.RootElement.GetProperty("operationId").GetString()!;
        Assert.Equal(time.GetUtcNow().AddMinutes(5), prepared.RootElement.GetProperty("expiresAtUtc").GetDateTimeOffset());
        await using (var db = contexts.CreateDbContext(owner))
        {
            Assert.Equal(time.GetUtcNow(), (await db.Owners.SingleAsync()).CreatedAtUtc);
            Assert.Equal(time.GetUtcNow(), (await db.PreparedMailboxOperations.SingleAsync()).CreatedAtUtc);
        }

        time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        Assert.Contains("\"status\":\"confirmed-dry-run\"", await operations(owner).ConfirmReviewAsync(operationId, "workiq", dryRun: true));

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Contains("\"status\":\"expired\"", await operations(owner).ConfirmReviewAsync(operationId, "workiq", dryRun: false));
        await using (var db = contexts.CreateDbContext(owner))
        {
            Assert.Equal(PreparedOperationStatus.Expired, (await db.PreparedMailboxOperations.SingleAsync()).Status);
        }
    }

    [PostgresFact]
    public async Task RetentionRemovesExpiredApprovalsAndOldTerminalJobsWithoutDeletingActiveWork()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var contexts = new OwnerContexts(factory);
        var now = new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero);
        var old = now - TimeSpan.FromDays(30);
        var owners = new[] { Guid.NewGuid(), Guid.NewGuid() };
        foreach (var owner in owners)
        {
            await AddOwnerAndStateAsync(contexts, owner, "personal", "approval", "synthetic");
            await using var db = contexts.CreateDbContext(owner);
            var approval = await db.PreparedMailboxOperations.SingleAsync();
            approval.ExpiresAtUtc = now;
            db.PreparedMailboxOperations.Add(new PreparedMailboxOperationRecord
            {
                OwnerId = owner, MailboxAlias = "personal", OperationId = "current", Folder = "Inbox",
                Type = MailboxOperationType.Review, Summary = "Synthetic", ExpiresAtUtc = now.AddMinutes(1), CreatedAtUtc = now
            });
            // Jobs are added in order, so a later one has a higher sequence.
            foreach (var (name, status, completedAt, alias) in new (string, WorkItemStatus, DateTimeOffset?, string?)[]
            {
                ("expired", WorkItemStatus.Completed, old, null),
                ("recent", WorkItemStatus.Failed, old.AddMinutes(1), null),
                ("running", WorkItemStatus.Running, null, null),
                ("queued", WorkItemStatus.Queued, null, null),
                // Only the latest Reconnect job of a kind on a connection keeps its sync paused.
                ("reconnect-superseded", WorkItemStatus.Reconnect, old, "personal"),
                ("reconnect-latest", WorkItemStatus.Reconnect, old, "personal"),
            })
            {
                var id = Guid.NewGuid();
                db.Jobs.Add(new Job
                {
                    Id = id, ExecutionId = id, OwnerId = owner, Lane = alias ?? "", IdempotencyKey = name, ConnectionAlias = alias,
                    Kind = alias is null ? JobKind.AnalyzeDashboard : MailJobKinds.SyncInbox,
                    Payload = "{}", Status = status, CreatedAt = old, UpdatedAt = old, AvailableAt = old, CompletedAt = completedAt
                });
                await db.SaveChangesAsync();
            }
        }

        var retention = new DatabaseRetentionStore(factory, new FakeTimeProvider(now));
        await retention.PruneAsync(default);
        await retention.PruneAsync(default);
        foreach (var owner in owners)
        {
            await using var db = contexts.CreateDbContext(owner);
            Assert.Equal("current", (await db.PreparedMailboxOperations.SingleAsync()).OperationId);
            Assert.Equal(new[] { "queued", "recent", "reconnect-latest", "running" }, await db.Jobs.OrderBy(j => j.IdempotencyKey)
                .Select(j => j.IdempotencyKey).ToArrayAsync());
            Assert.True((await db.AccountConnections.SingleAsync()).IsSelected);
        }
    }

    private static ServiceProvider CreateDataProtectionProvider(
        IDbContextFactory<TayOsDbContext> dbFactory,
        IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(dbFactory);
        services.AddPostgresDataProtection(configuration, isDevelopment: false);
        return services.BuildServiceProvider();
    }

    private static async Task AddOwnerAndStateAsync(
        OwnerContexts factory,
        Guid ownerId,
        string alias,
        string operationId,
        string displayName)
    {
        await using var db = await factory.CreateDbContextAsync(ownerId);
        db.Owners.Add(new OwnerRecord { Id = ownerId, CreatedAtUtc = DateTimeOffset.UtcNow });
        db.AccountConnections.Add(new AccountConnection
        {
            OwnerId = ownerId,
            Alias = alias,
            Provider = "personal",
            DisplayName = displayName,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            IsSelected = true
        });
        db.PreparedMailboxOperations.Add(new PreparedMailboxOperationRecord
        {
            OwnerId = ownerId,
            OperationId = operationId,
            Type = MailboxOperationType.Review,
            MailboxAlias = alias,
            Folder = "Inbox",
            MessageIds = [],
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(5),
            Summary = displayName,
            CreatedAtUtc = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
    }
}
