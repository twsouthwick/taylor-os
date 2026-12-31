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
    // Rows are stamped with a fixed instant, so no assertion depends on the wall clock.
    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    [PostgresFact]
    public async Task FreshMigrationScopesReadsAndWritesToTheOwner()
    {
        await using var testDatabase = await postgres.CreateEmptyAsync();
        var dbFactory = testDatabase.CreateContextFactory();
        await PostgresTestDatabase.ApplyMigrationsAsync(dbFactory);

        var ownerA = Guid.NewGuid();
        var ownerB = Guid.NewGuid();
        var scopedFactory = new OwnerContexts(dbFactory);
        await AddOwnerAndStateAsync(scopedFactory, ownerA, "same-alias", "owner-a");
        await AddOwnerAndStateAsync(scopedFactory, ownerB, "same-alias", "owner-b");

        await using (var ownerContext = await scopedFactory.CreateDbContextAsync(ownerA))
        {
            Assert.Equal("owner-a", await ownerContext.AccountConnections
                .Where(account => account.Alias == "same-alias")
                .Select(account => account.DisplayName)
                .SingleAsync());
        }

        await using (var ownerContext = await scopedFactory.CreateDbContextAsync(ownerB))
        {
            Assert.Equal("owner-b", await ownerContext.AccountConnections.Select(account => account.DisplayName).SingleAsync());
        }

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
                CreatedAtUtc = CreatedAt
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
        }

        await PostgresTestDatabase.ApplyMigrationsAsync(dbFactory);
        await using var migratedContext = dbFactory.CreateDbContext();
        Assert.Empty(await migratedContext.Database.GetPendingMigrationsAsync());
    }

    [PostgresFact]
    public async Task ProtectedPayloadsAndOwnerStateSurviveRestartWithThePersistedKeyRing()
    {
        await using var testDatabase = await postgres.CreateAppMigratedAsync();
        var dbFactory = testDatabase.CreateContextFactory([new JobsModel()]);

        const string issuer = "https://identity.example.test";
        const string alias = "personal";
        const string summary = "synthetic job summary";
        var users = new AppUserStore(dbFactory, TimeProvider.System);
        var alice = await users.ResolveAsync(issuer, "alice", null, default);
        var bob = await users.ResolveAsync(issuer, "bob", null, default);
        var contexts = new OwnerContexts(dbFactory);
        var time = CreatedAt;

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Taylor OS synthetic test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(CreatedAt.AddYears(-1), CreatedAt.AddYears(100));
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
                var firstCache = new ProtectedJobData(first.GetRequiredService<IDataProtectionProvider>());
                await using var before = contexts.CreateDbContext(alice);
                before.AccountConnections.Add(new AccountConnection { OwnerId = alice, Alias = alias, CreatedAtUtc = time });
                before.Jobs.Add(new Job
                {
                    Id = jobId, ExecutionId = jobId, OwnerId = alice, Lane = alias, ConnectionAlias = alias,
                    Kind = MailJobKinds.SummarizeMessages, IdempotencyKey = "synthetic:summary", Status = WorkItemStatus.Completed,
                    Payload = JsonSerializer.Serialize(new DashboardJobPayload("mail", "Summarize", null)),
                    Result = firstCache.SealResult(alice, jobId,
                        JsonSerializer.Serialize(new JobResult([new("synthetic", "Summary", summary, null, "mail")], [], 1, 0))),
                    CreatedAt = time, UpdatedAt = time, AvailableAt = time, CompletedAt = time
                });
                await before.SaveChangesAsync();
            }

            var key = Assert.Single(new DatabaseXmlRepository(dbFactory).GetAllElements());
            Assert.Contains(key.Descendants(), element => element.Name.LocalName == "encryptedSecret");
            Assert.DoesNotContain(key.Descendants(), element => element.Name.LocalName == "masterKey");

            await using var db = contexts.CreateDbContext(alice);
            Assert.DoesNotContain(summary, (await db.Jobs.SingleAsync()).Result);

            var restartedFactory = testDatabase.CreateContextFactory([new JobsModel()]);
            var restartedContexts = new OwnerContexts(restartedFactory);
            using var second = CreateDataProtectionProvider(restartedFactory, configuration);
            await PostgresTestDatabase.ApplyMigrationsAsync(restartedFactory);
            var cache = new ProtectedJobData(second.GetRequiredService<IDataProtectionProvider>());

            var signedInAgain = await new AppUserStore(restartedFactory, TimeProvider.System).ResolveAsync(issuer, "alice", "new@example.test", default);
            Assert.Equal(alice, signedInAgain);
            var changes = new OwnerChanges(TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<OwnerChanges>.Instance);
            var queue = new JobQueue(restartedContexts.User(signedInAgain), new JobSignals(), cache, changes);
            var job = Assert.IsType<JobSnapshot>(await queue.GetAsync(jobId, default));
            Assert.Equal(summary, Assert.Single(queue.ReadResult(job)!.Summaries).Value);
            Assert.Null(await new JobQueue(restartedContexts.User(bob), new JobSignals(), cache, changes).GetAsync(jobId, default));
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
        // Arrange
        await using var testDatabase = await postgres.CreateEmptyAsync();
        var dbFactory = testDatabase.CreateContextFactory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var cancellationToken = timeout.Token;
        var contribution = new OverlapRecorder();
        var acquiring = new List<Task>();
        ServiceProvider Instance()
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            acquiring.Add(started.Task);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(dbFactory);
            services.AddSingleton<IDatabaseMigration>(contribution);
            services.AddPostgresDatabaseMigrator();
            services.AddSingleton<IDatabaseMigrationLock>(new SignalingLock(new PostgresDatabaseMigrationLock(dbFactory), started));
            return services.BuildServiceProvider();
        }

        await using var first = Instance();
        await using var second = Instance();
        Task Start(ServiceProvider instance) =>
            instance.GetServices<IHostedService>().OfType<DatabaseMigrator>().Single().StartingAsync(cancellationToken);

        // Act
        Task runs;
        await using (await new PostgresDatabaseMigrationLock(dbFactory).AcquireAsync(cancellationToken))
        {
            runs = Task.WhenAll(Start(first), Start(second));
            await Task.WhenAll(acquiring).WaitAsync(cancellationToken);

            Assert.False(runs.IsCompleted, "Both migrators must wait for the lock.");
            Assert.Equal(0, contribution.Runs);
            await using var db = dbFactory.CreateDbContext();
            Assert.NotEmpty(await db.Database.GetPendingMigrationsAsync(cancellationToken));
        }

        await contribution.Entered.WaitAsync(cancellationToken);
        var activeWhileHeld = contribution.Active;
        bool lockFreeWhileHeld;
        await using (var independent = new NpgsqlConnection(testDatabase.ConnectionString))
        {
            await independent.OpenAsync(cancellationToken);
            await using var probe = new NpgsqlCommand(
                "SELECT pg_catalog.pg_try_advisory_lock(pg_catalog.hashtextextended('taylor-os:database-migrator', 0))", independent);
            lockFreeWhileHeld = (bool)(await probe.ExecuteScalarAsync(cancellationToken))!;
        }
        contribution.Proceed();
        await runs;

        // Assert
        Assert.Equal(1, activeWhileHeld);
        Assert.False(lockFreeWhileHeld, "A running migration must hold the database lock.");
        Assert.Equal(2, contribution.Runs);
        Assert.Equal(1, contribution.MostAtOnce);
        await using var migrated = dbFactory.CreateDbContext();
        Assert.Empty(await migrated.Database.GetPendingMigrationsAsync(cancellationToken));
    }

    /// <summary>Signals when a migrator starts to acquire the real database lock.</summary>
    private sealed class SignalingLock(IDatabaseMigrationLock inner, TaskCompletionSource started) : IDatabaseMigrationLock
    {
        public Task<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken)
        {
            var acquired = inner.AcquireAsync(cancellationToken);
            started.TrySetResult();
            return acquired;
        }
    }

    /// <summary>
    /// Records how many migrations run at once. The first run holds its migrator's lock until the test lets it proceed,
    /// so a second migrator that didn't wait for the lock would be counted alongside it.
    /// </summary>
    private sealed class OverlapRecorder : IDatabaseMigration
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _proceed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _active;
        private int _runs;
        private int _mostAtOnce;

        public string Name => "synthetic";

        public IReadOnlyCollection<string> DependsOn => [];

        public int Runs => _runs;

        public int Active => Volatile.Read(ref _active);

        public int MostAtOnce => _mostAtOnce;

        public Task Entered => _entered.Task;

        public void Proceed() => _proceed.TrySetResult();

        public async ValueTask<DbContext> CreateContextAsync(CancellationToken cancellationToken)
        {
            var active = Interlocked.Increment(ref _active);
            int most;
            while ((most = _mostAtOnce) < active && Interlocked.CompareExchange(ref _mostAtOnce, active, most) != most)
            {
            }

            _entered.TrySetResult();
            await _proceed.Task.WaitAsync(cancellationToken);
            Interlocked.Decrement(ref _active);
            Interlocked.Increment(ref _runs);
            return new DbContext(new DbContextOptionsBuilder().UseNpgsql("Host=127.0.0.1;Database=unused").Options);
        }
    }

    [PostgresFact]
    public async Task RetentionRemovesOldTerminalJobsWithoutDeletingActiveWork()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory([new JobsModel()]);
        var contexts = new OwnerContexts(factory);
        var now = new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero);
        var old = now - TimeSpan.FromDays(30);
        var owners = new[] { Guid.NewGuid(), Guid.NewGuid() };
        foreach (var owner in owners)
        {
            await AddOwnerAndStateAsync(contexts, owner, "personal", "synthetic");
            await using var db = contexts.CreateDbContext(owner);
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

        var jobStore = new UserJobStateStore(contexts.User(owners[0]), new ProtectedJobData(new EphemeralDataProtectionProvider()));
        var retention = new JobHistoryRetention(factory, jobStore);
        await retention.PruneAsync(now, default);
        await retention.PruneAsync(now, default);
        foreach (var owner in owners)
        {
            await using var db = contexts.CreateDbContext(owner);
            Assert.Equal(new[] { "queued", "recent", "reconnect-latest", "running" }, await db.Jobs.OrderBy(j => j.IdempotencyKey)
                .Select(j => j.IdempotencyKey).ToArrayAsync());
            Assert.Single(await db.AccountConnections.ToListAsync());
        }
    }

    [PostgresFact]
    public async Task ConcurrentReplicasSavingTheSameImageHandleKeyKeepOnlyTheFirst()
    {
        // Arrange
        await using var testDatabase = await postgres.CreateAppMigratedAsync();
        var dbFactory = testDatabase.CreateContextFactory();
        await using var first = dbFactory.CreateDbContext();
        await using var second = dbFactory.CreateDbContext();
        var keys = new[] { first, second }.Select((db, i) => (db, key: new ImageHandleKeyRecord
        {
            Id = 700,
            CreatedAtUtc = CreatedAt,
            ProtectedKey = [(byte)(i + 1), 2, 3]
        })).ToArray();

        // Act
        var inserted = await Task.WhenAll(keys.Select(pair => pair.db.StoreImageHandleKeyAsync(pair.key, default)));

        // Assert
        Assert.Equal(1, inserted.Sum());
        await using var reader = dbFactory.CreateDbContext();
        var saved = Assert.Single(await reader.ImageHandleKeys.ToListAsync());
        Assert.Equal(keys[Array.IndexOf(inserted, 1)].key.ProtectedKey, saved.ProtectedKey);
    }

    private static ServiceProvider CreateDataProtectionProvider(
        IDbContextFactory<TayOsDbContext> dbFactory,
        IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(dbFactory);
        services.AddDatabaseDataProtection(configuration, isDevelopment: false);
        return services.BuildServiceProvider();
    }

    private static async Task AddOwnerAndStateAsync(
        OwnerContexts factory,
        Guid ownerId,
        string alias,
        string displayName)
    {
        await using var db = await factory.CreateDbContextAsync(ownerId);
        db.Owners.Add(new OwnerRecord { Id = ownerId, CreatedAtUtc = CreatedAt });
        db.AccountConnections.Add(new AccountConnection
        {
            OwnerId = ownerId,
            Alias = alias,
            Provider = "personal",
            DisplayName = displayName,
            CreatedAtUtc = CreatedAt
        });
        await db.SaveChangesAsync();
    }
}
