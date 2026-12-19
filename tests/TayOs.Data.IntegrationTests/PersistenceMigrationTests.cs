using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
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
        await MigrateAsync(dbFactory);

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
            Assert.Equal("owner-a", await ownerContext.MailboxAccounts
                .Where(account => account.Alias == "same-alias")
                .Select(account => account.DisplayName)
                .SingleAsync());
            Assert.Equal(PreparedOperationStatus.Canceled,
                await ownerContext.PreparedMailboxOperations.Select(operation => operation.Status).SingleAsync());
        }

        await using (var ownerContext = await scopedFactory.CreateDbContextAsync(ownerB))
        {
            Assert.Equal("owner-b", await ownerContext.MailboxAccounts.Select(account => account.DisplayName).SingleAsync());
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
            Assert.Empty(await unscopedContext.MailboxAccounts.ToListAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => unscopedContext.SaveChangesAsync());
            unscopedContext.MailboxAccounts.Add(new MailboxAccount { Alias = "unscoped" });
            await Assert.ThrowsAsync<InvalidOperationException>(() => unscopedContext.SaveChangesAsync());
        }

        await using (var wrongOwnerContext = await scopedFactory.CreateDbContextAsync(ownerA))
        {
            wrongOwnerContext.MailboxAccounts.Add(new MailboxAccount
            {
                OwnerId = ownerB,
                Alias = "cross-owner-write",
                CreatedAtUtc = DateTimeOffset.UtcNow
            });
            await Assert.ThrowsAsync<InvalidOperationException>(() => wrongOwnerContext.SaveChangesAsync());
        }

        await using var firstUpdate = await scopedFactory.CreateDbContextAsync(ownerA);
        await using var concurrentUpdate = await scopedFactory.CreateDbContextAsync(ownerA);
        var firstAccount = await firstUpdate.MailboxAccounts.SingleAsync(account => account.Alias == "same-alias");
        var concurrentAccount = await concurrentUpdate.MailboxAccounts.SingleAsync(account => account.Alias == "same-alias");
        firstAccount.Provider = "first";
        await firstUpdate.SaveChangesAsync();
        concurrentAccount.Provider = "stale";
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => concurrentUpdate.SaveChangesAsync());

        await using (var ownerContext = await scopedFactory.CreateDbContextAsync(ownerA))
        {
            ownerContext.Owners.Remove(await ownerContext.Owners.SingleAsync());
            await ownerContext.SaveChangesAsync();
            Assert.Empty(await ownerContext.MailboxAccounts.ToListAsync());
            Assert.Empty(await ownerContext.PreparedMailboxOperations.ToListAsync());
        }

        await MigrateAsync(dbFactory);
        await using var migratedContext = dbFactory.CreateDbContext();
        Assert.Empty(await migratedContext.Database.GetPendingMigrationsAsync());
    }

    [PostgresFact]
    public async Task DurableJobsMigrationPreservesExistingOwnerAndConnection()
    {
        await using var testDatabase = await postgres.CreateEmptyAsync();
        var dbFactory = testDatabase.CreateContextFactory();
        await using var db = dbFactory.CreateDbContext();
        await db.GetService<IMigrator>().MigrateAsync("20261216150000_InitialOwnerScopedPersistence");

        var ownerId = Guid.NewGuid();
        var scopedFactory = new OwnerContexts(dbFactory);
        await AddOwnerAndStateAsync(scopedFactory, ownerId, "personal", "approved-preview", "synthetic", initialSchema: true);
        await MigrateAsync(dbFactory);

        await using var owner = await scopedFactory.CreateDbContextAsync(ownerId);
        Assert.Single(await owner.Owners.ToListAsync());
        Assert.Equal("personal", (await owner.MailboxAccounts.SingleAsync()).Alias);
        Assert.Equal("approved-preview", (await owner.PreparedMailboxOperations.SingleAsync()).OperationId);
        Assert.Empty(await owner.Jobs.ToListAsync());
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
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
            Assert.Equal(1, await db.MailboxAccounts.Where(account => account.Alias == alias).ExecuteDeleteAsync());
            Assert.Empty(await db.PreparedMailboxOperations.ToListAsync());
        }

        Assert.Contains("\"status\":\"not-found\"",
            await operations(ownerA).ConfirmReviewAsync(operationId, alias, dryRun: false));
        Assert.Contains("\"status\":\"mailbox-not-found\"", await operations(ownerA).PrepareReviewAsync(alias, "Inbox", 0));
        Assert.Contains("\"status\":\"confirmed-dry-run\"",
            await operations(ownerB).ConfirmReviewAsync(operationId, alias, dryRun: true));
    }

    [PostgresFact]
    public async Task KnownEnsureCreatedBaselineIsResetBeforeOwnerScopedMigration()
    {
        await using var testDatabase = await postgres.CreateEmptyAsync();
        await CreateLegacyEnsureCreatedSchemaAsync(testDatabase.ConnectionString);

        var dbFactory = testDatabase.CreateContextFactory();
        await MigrateAsync(dbFactory);

        await using var ownerContext = dbFactory.CreateDbContext();
        Assert.Empty(await ownerContext.MailboxAccounts.IgnoreQueryFilters().ToListAsync());
        Assert.Empty(await ownerContext.PreparedMailboxOperations.IgnoreQueryFilters().ToListAsync());
        Assert.Empty(await ownerContext.Database.GetPendingMigrationsAsync());

        var tableNames = await ReadTableNamesAsync(testDatabase.ConnectionString);
        Assert.Contains("owners", tableNames);
        Assert.Contains("data_protection_keys", tableNames);
        Assert.Contains("jobs", tableNames);
        Assert.DoesNotContain("legacy_mailbox_accounts", tableNames);
    }

    [PostgresFact]
    public async Task UnknownPartialEnsureCreatedSchemaIsLeftUntouched()
    {
        await using var testDatabase = await postgres.CreateEmptyAsync();
        await using (var connection = new NpgsqlConnection(testDatabase.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "CREATE TABLE mailbox_accounts (\"Alias\" text PRIMARY KEY); INSERT INTO mailbox_accounts (\"Alias\") VALUES ('synthetic');",
                connection);
            await command.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => MigrateAsync(testDatabase.CreateContextFactory()));

        await using var verifyConnection = new NpgsqlConnection(testDatabase.ConnectionString);
        await verifyConnection.OpenAsync();
        await using var verifyCommand = new NpgsqlCommand("SELECT \"Alias\" FROM mailbox_accounts", verifyConnection);
        Assert.Equal("synthetic", await verifyCommand.ExecuteScalarAsync());
    }

    [PostgresTheory]
    [InlineData("CREATE TABLE owners (marker text); INSERT INTO owners VALUES ('synthetic');",
        "EXISTS (SELECT 1 FROM owners WHERE marker = 'synthetic')")]
    [InlineData("CREATE TABLE data_protection_keys (marker text); INSERT INTO data_protection_keys VALUES ('synthetic');",
        "EXISTS (SELECT 1 FROM data_protection_keys WHERE marker = 'synthetic')")]
    [InlineData("CREATE TYPE owners AS ENUM ('synthetic');", "to_regtype('owners') IS NOT NULL")]
    public async Task MixedBaselineKeepsLegacyTablesAndData(string createExtraObject, string extraObjectStillExists)
    {
        await using var testDatabase = await postgres.CreateEmptyAsync();
        await CreateLegacyEnsureCreatedSchemaAsync(testDatabase.ConnectionString);
        await using var connection = new NpgsqlConnection(testDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(createExtraObject, connection);
        await command.ExecuteNonQueryAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => MigrateAsync(testDatabase.CreateContextFactory()));

        command.CommandText = $"""
            SELECT EXISTS (SELECT 1 FROM mailbox_accounts WHERE "Alias" = 'legacy-synthetic')
                AND EXISTS (SELECT 1 FROM prepared_mailbox_operations WHERE "OperationId" = 'legacy-synthetic-operation')
                AND ({extraObjectStillExists})
            """;
        Assert.Equal(true, await command.ExecuteScalarAsync());
        Assert.DoesNotContain("__EFMigrationsHistory", await ReadTableNamesAsync(testDatabase.ConnectionString));
    }

    [PostgresFact]
    public async Task ConcurrentBootstrapsWaitOnDatabaseLockBeforeResetAndMigrate()
    {
        await using var testDatabase = await postgres.CreateEmptyAsync();
        await CreateLegacyEnsureCreatedSchemaAsync(testDatabase.ConnectionString);
        var dbFactory = testDatabase.CreateContextFactory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var cancellationToken = timeout.Token;
        await using var lockHolder = new NpgsqlConnection(testDatabase.ConnectionString);
        await lockHolder.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT pg_catalog.pg_advisory_lock(pg_catalog.hashtextextended('taylor-os:web-schema-bootstrap', 0))",
            lockHolder);
        await command.ExecuteNonQueryAsync(cancellationToken);

        var migrations = Task.WhenAll(MigrateAsync(dbFactory, cancellationToken), MigrateAsync(dbFactory, cancellationToken));
        try
        {
            command.CommandText = """
                SELECT count(*) FROM pg_catalog.pg_locks
                WHERE locktype = 'advisory' AND NOT granted
                    AND pg_backend_pid() = ANY(pg_catalog.pg_blocking_pids(pid))
                """;
            while (!migrations.IsCompleted && !Equals(2L, await command.ExecuteScalarAsync(cancellationToken)))
            {
                await Task.Delay(20, cancellationToken);
            }

            Assert.False(migrations.IsCompleted, "Both startups must wait before modifying the legacy schema.");
            command.CommandText = "SELECT \"Alias\" FROM mailbox_accounts";
            Assert.Equal("legacy-synthetic", await command.ExecuteScalarAsync(cancellationToken));
        }
        finally
        {
            await lockHolder.CloseAsync();
            await migrations;
        }

        await using var db = dbFactory.CreateDbContext();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.Empty(await db.MailboxAccounts.IgnoreQueryFilters().ToListAsync());
        Assert.Empty(await db.PreparedMailboxOperations.IgnoreQueryFilters().ToListAsync());
    }

    [PostgresFact]
    public async Task UpgradeKeepsCalendarOnlyForConnectionsThatProvedCalendarAccess()
    {
        await using var testDatabase = await postgres.CreateEmptyAsync();
        var dbFactory = testDatabase.CreateContextFactory();
        await using (var before = dbFactory.CreateDbContext())
        {
            await before.GetService<IMigrator>().MigrateAsync("20261218182305_AddAgenticCleanup");
        }

        var owner = await new AppUserStore(dbFactory, TimeProvider.System).ResolveAsync("https://identity.example.test", "alice", null, default);
        var contexts = new OwnerContexts(dbFactory);
        var time = DateTimeOffset.UtcNow;
        await using (var before = contexts.CreateDbContext(owner))
        {
            foreach (var (alias, provider, synced) in new[]
            {
                ("synced-outlook", "graph", (DateTimeOffset?)time), ("unsynced-outlook", "graph", null), ("gmail", "google", null)
            })
            {
                // The current model has columns this migration adds, so seed the old tables directly.
                await before.Database.ExecuteSqlAsync($"""
                    INSERT INTO mailbox_accounts ("OwnerId", "Alias", "Provider", "DisplayName", "CreatedAtUtc", "IsSelected")
                    VALUES ({owner}, {alias}, {provider}, {alias}, {time}, false)
                    """);
                await before.Database.ExecuteSqlAsync($"""
                    INSERT INTO connected_accounts ("OwnerId", "Provider", "ProviderAccountId", "ConnectionId", "Revision",
                        "ProtectedTokens", "CleanupEnabled", "CalendarSyncedAt")
                    VALUES ({owner}, {provider}, {alias}, {alias}, {Guid.NewGuid()}, {new byte[] { 1 }}, false, {synced})
                    """);
            }
        }

        await using (var after = dbFactory.CreateDbContext())
        {
            await after.Database.MigrateAsync();
        }

        await using var db = contexts.CreateDbContext(owner);
        var capabilities = await db.ConnectedAccounts.ToDictionaryAsync(a => a.ConnectionId, a => a.Capabilities);
        Assert.Equal(ConnectedAccountCapabilities.Mail | ConnectedAccountCapabilities.Calendar, capabilities["synced-outlook"]);
        Assert.Equal(ConnectedAccountCapabilities.Mail, capabilities["unsynced-outlook"]);
        Assert.Equal(ConnectedAccountCapabilities.Mail, capabilities["gmail"]);
    }

    [PostgresFact]
    public async Task UpgradeSealsExistingPayloadsAndRestoresOwnerStateAcrossInstances()
    {
        await using var testDatabase = await postgres.CreateEmptyAsync();
        var dbFactory = testDatabase.CreateContextFactory();
        await using (var before = dbFactory.CreateDbContext())
        {
            await before.GetService<IMigrator>().MigrateAsync("20261217155454_AddMessageEmbeddings");
        }

        const string issuer = "https://identity.example.test";
        const string alias = "personal";
        const string messageId = "synthetic-message";
        const string preview = "legacy: synthetic snippet";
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
        var jobId = Guid.NewGuid();
        await using (var before = contexts.CreateDbContext(alice))
        {
            before.InboxSyncStates.Add(new InboxSyncState
            {
                OwnerId = alice, MailboxAlias = alias, Cursor = cursor,
                Status = InboxSyncStatus.Succeeded, LastSuccessAtUtc = time, LastAttemptAtUtc = time
            });
            before.Jobs.Add(new Job
            {
                Id = jobId, ExecutionId = jobId, OwnerId = alice, Lane = alias, ConnectionAlias = alias,
                Kind = JobKind.SummarizeMessages, IdempotencyKey = "synthetic:summary", Status = WorkItemStatus.Completed,
                Payload = JsonSerializer.Serialize(new DashboardJobPayload("mail", "Summarize", null)),
                Result = JsonSerializer.Serialize(new JobResult([new("synthetic", "Summary", summary, null, "mail")], [], 1, 0)),
                CreatedAt = time, UpdatedAt = time, AvailableAt = time, CompletedAt = time
            });
            await before.SaveChangesAsync();
            // The current model has columns that later migrations add, so seed the old inbox table directly.
            await before.Database.ExecuteSqlAsync($"""
                INSERT INTO inbox_messages ("OwnerId", "MailboxAlias", "ProviderMessageId", "Sender", "Subject", "Preview",
                    "ReceivedAtUtc", "FirstSeenAtUtc", "UpdatedAtUtc", "IsRead", "ContentVersion", "Attention", "Suggestion",
                    "ClassificationRationale", "ClassifiedAtUtc")
                VALUES ({alice}, {alias}, {messageId}, 'sender@example.test', 'Synthetic mail', {preview}, {time}, {time}, {time},
                    false, 0, 'Reply', 'Keep', {rationale}, {time})
                """);
            // More than one keyset page, with IDs whose order differs between the database locale and collation "C".
            await before.Database.ExecuteSqlAsync($"""
                INSERT INTO inbox_messages ("OwnerId", "MailboxAlias", "ProviderMessageId", "Sender", "Subject", "Preview",
                    "ReceivedAtUtc", "FirstSeenAtUtc", "UpdatedAtUtc", "IsRead", "ContentVersion")
                SELECT {alice}, {alias}, CASE WHEN n % 2 = 0 THEN 'B-' ELSE 'a-' END || n, 'sender@example.test', 'Bulk',
                    'bulk preview ' || n, {time}, {time}, {time}, false, 1
                FROM generate_series(1, 300) AS n
                """);
        }

        var missingKey = await Assert.ThrowsAsync<InvalidOperationException>(() => MigrateAsync(dbFactory));
        Assert.Contains("Data Protection key ring", missingKey.Message);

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

            using (var first = CreateDataProtectionProvider(dbFactory, configuration))
            {
                await using var migrating = dbFactory.CreateDbContext();
                await EnsureCreatedDatabaseUpgrader.MigrateAsync(migrating, NullLogger.Instance,
                    managedProtection: first.GetRequiredService<IDataProtectionProvider>());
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
            Assert.False(await db.InboxMessages.AnyAsync(m => m.Preview!.StartsWith("legacy:")));
            Assert.Equal(0, await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pending_payload_backfills").SingleAsync());

            var restartedFactory = testDatabase.CreateContextFactory();
            var restartedContexts = new OwnerContexts(restartedFactory);
            using var second = CreateDataProtectionProvider(restartedFactory, configuration);
            // A completed backfill is never rescanned, so this deliberately prefixed value is left as written.
            await db.Database.ExecuteSqlAsync($"""UPDATE inbox_messages SET "Preview" = 'legacy:sentinel' WHERE "ProviderMessageId" = 'a-1'""");
            await MigrateAsync(restartedFactory);
            Assert.Equal("legacy:sentinel", (await db.InboxMessages.AsNoTracking().SingleAsync(m => m.ProviderMessageId == "a-1")).Preview);
            var cache = second.GetRequiredService<ProtectedCache>();
            Assert.Throws<CryptographicException>(() => cache.ForMailbox(bob, alias, "preview", messageId).Unprotect(storedMessage.Preview!));
            Assert.Throws<CryptographicException>(() => cache.ForMailbox(alice, alias, "preview", "different-message").Unprotect(storedMessage.Preview!));

            var signedInAgain = await new AppUserStore(restartedFactory, TimeProvider.System).ResolveAsync(issuer, "alice", "new@example.test", default);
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
            Assert.Equal("bulk preview 299", bodies["a-299"]);
            Assert.Equal("bulk preview 300", bodies["B-300"]);
            Assert.Equal("", bodies["a-1"]);
            Assert.Equal(299, bodies.Count(b => b.Value.StartsWith("bulk preview ", StringComparison.Ordinal)));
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
            foreach (var (name, status, completedAt) in new (string, WorkItemStatus, DateTimeOffset?)[]
            {
                ("expired", WorkItemStatus.Completed, old),
                ("recent", WorkItemStatus.Failed, old.AddMinutes(1)),
                ("running", WorkItemStatus.Running, null),
                ("queued", WorkItemStatus.Queued, null)
            })
            {
                var id = Guid.NewGuid();
                db.Jobs.Add(new Job
                {
                    Id = id, ExecutionId = id, OwnerId = owner, Lane = "", IdempotencyKey = name,
                    Payload = "{}", Status = status, CreatedAt = old, UpdatedAt = old, AvailableAt = old, CompletedAt = completedAt
                });
            }
            await db.SaveChangesAsync();
        }

        var retention = new DatabaseRetentionStore(factory, new FakeTimeProvider(now));
        await retention.PruneAsync(default);
        await retention.PruneAsync(default);
        foreach (var owner in owners)
        {
            await using var db = contexts.CreateDbContext(owner);
            Assert.Equal("current", (await db.PreparedMailboxOperations.SingleAsync()).OperationId);
            Assert.Equal(new[] { "queued", "recent", "running" }, await db.Jobs.OrderBy(j => j.IdempotencyKey)
                .Select(j => j.IdempotencyKey).ToArrayAsync());
            Assert.True((await db.MailboxAccounts.SingleAsync()).IsSelected);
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

    private static async Task MigrateAsync(
        IDbContextFactory<TayOsDbContext> dbFactory,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        await EnsureCreatedDatabaseUpgrader.MigrateAsync(db, NullLogger.Instance, cancellationToken);
    }

    private static async Task AddOwnerAndStateAsync(
        OwnerContexts factory,
        Guid ownerId,
        string alias,
        string operationId,
        string displayName,
        bool initialSchema = false)
    {
        await using var db = await factory.CreateDbContextAsync(ownerId);
        db.Owners.Add(new OwnerRecord { Id = ownerId, CreatedAtUtc = DateTimeOffset.UtcNow });
        db.MailboxAccounts.Add(new MailboxAccount
        {
            OwnerId = ownerId,
            Alias = alias,
            Provider = "personal",
            DisplayName = displayName,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            IsSelected = true
        });
        if (initialSchema)
        {
            // The current model has columns that later migrations add, so seed the old table directly.
            await db.SaveChangesAsync();
            var now = DateTimeOffset.UtcNow;
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO prepared_mailbox_operations ("OwnerId", "OperationId", "Type", "MailboxAlias", "Folder",
                    "MessageIds", "ExpiresAtUtc", "Summary", "Status", "CreatedAtUtc")
                VALUES ({ownerId}, {operationId}, 'Review', {alias}, 'Inbox', '[]', {now.AddMinutes(5)}, {displayName}, 'Prepared', {now})
                """);
            return;
        }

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

    private static async Task CreateLegacyEnsureCreatedSchemaAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            CREATE TABLE mailbox_accounts (
                "Alias" character varying(64) PRIMARY KEY,
                "Provider" character varying(32) NOT NULL,
                "DisplayName" character varying(256),
                "CreatedAtUtc" timestamp with time zone NOT NULL,
                "LastUsedAtUtc" timestamp with time zone,
                "IsSelected" boolean NOT NULL
            );
            CREATE UNIQUE INDEX "IX_mailbox_accounts_IsSelected"
                ON mailbox_accounts ("IsSelected") WHERE "IsSelected" = true;
            CREATE TABLE prepared_mailbox_operations (
                "OperationId" character varying(64) PRIMARY KEY,
                "Type" character varying(32) NOT NULL,
                "MailboxAlias" character varying(64) NOT NULL,
                "Folder" character varying(256) NOT NULL,
                "MessageIds" text NOT NULL,
                "DestinationFolderId" text,
                "TargetFolderId" text,
                "ExpiresAtUtc" timestamp with time zone NOT NULL,
                "Summary" character varying(1024) NOT NULL,
                "Status" character varying(32) NOT NULL,
                "CreatedAtUtc" timestamp with time zone NOT NULL
            );
            CREATE INDEX "IX_prepared_mailbox_operations_ExpiresAtUtc"
                ON prepared_mailbox_operations ("ExpiresAtUtc");
            INSERT INTO mailbox_accounts
                ("Alias", "Provider", "DisplayName", "CreatedAtUtc", "LastUsedAtUtc", "IsSelected")
            VALUES ('legacy-synthetic', 'personal', 'must-not-adopt', now(), now(), true);
            INSERT INTO prepared_mailbox_operations
                ("OperationId", "Type", "MailboxAlias", "Folder", "MessageIds", "ExpiresAtUtc", "Summary", "Status", "CreatedAtUtc")
            VALUES ('legacy-synthetic-operation', 'Review', 'legacy-synthetic', 'Inbox', '[]',
                    now() + interval '5 minutes', 'must-not-adopt', 'Prepared', now());
            """,
            connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<HashSet<string>> ReadTableNamesAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT table_name FROM information_schema.tables WHERE table_schema = current_schema()",
            connection);
        await using var reader = await command.ExecuteReaderAsync();
        var names = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }
}
