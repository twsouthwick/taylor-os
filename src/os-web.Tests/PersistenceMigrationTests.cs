using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TayOs.Data;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

public sealed class PersistenceMigrationTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task FreshMigrationScopesReadsAndWritesToTheOwner()
    {
        await using var testDatabase = await PostgresTestDatabase.CreateAsync();
        var dbFactory = testDatabase.CreateContextFactory();
        await MigrateAsync(dbFactory);

        var ownerA = Guid.NewGuid();
        var ownerB = Guid.NewGuid();
        var scopedFactory = new OwnerScopedDbContextFactory(dbFactory);
        await AddOwnerAndStateAsync(scopedFactory, ownerA, "same-alias", "same-operation", "owner-a");
        await AddOwnerAndStateAsync(scopedFactory, ownerB, "same-alias", "same-operation", "owner-b");

        var selectionStore = new MailboxSelectionStore(scopedFactory);
        selectionStore.Save(ownerA, new MailboxSelectionState
        {
            SelectedAlias = "new-alias",
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });
        Assert.Equal("new-alias", selectionStore.Load(ownerA).SelectedAlias);
        Assert.Equal("same-alias", selectionStore.Load(ownerB).SelectedAlias);

        var operationService = new MailboxOperationService(scopedFactory);
        Assert.Contains(
            "\"status\":\"canceled\"",
            operationService.CancelOperation(ownerA, "same-operation"),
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

        selectionStore.Load(ownerA);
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

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DurableJobsMigrationPreservesExistingOwnerAndConnection()
    {
        await using var testDatabase = await PostgresTestDatabase.CreateAsync();
        var dbFactory = testDatabase.CreateContextFactory();
        await using var db = dbFactory.CreateDbContext();
        await db.GetService<IMigrator>().MigrateAsync("20261216150000_InitialOwnerScopedPersistence");

        var ownerId = Guid.NewGuid();
        var scopedFactory = new OwnerScopedDbContextFactory(dbFactory);
        await AddOwnerAndStateAsync(scopedFactory, ownerId, "personal", "approved-preview", "synthetic", initialSchema: true);
        await MigrateAsync(dbFactory);

        await using var owner = await scopedFactory.CreateDbContextAsync(ownerId);
        Assert.Single(await owner.Owners.ToListAsync());
        Assert.Equal("personal", (await owner.MailboxAccounts.SingleAsync()).Alias);
        Assert.Equal("approved-preview", (await owner.PreparedMailboxOperations.SingleAsync()).OperationId);
        Assert.Empty(await owner.Jobs.ToListAsync());
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RemovingMailboxRevokesOnlyItsPreparedOperations()
    {
        await using var testDatabase = await PostgresTestDatabase.CreateAsync();
        var dbFactory = testDatabase.CreateContextFactory();
        await MigrateAsync(dbFactory);

        var ownerA = Guid.NewGuid();
        var ownerB = Guid.NewGuid();
        var scopedFactory = new OwnerScopedDbContextFactory(dbFactory);
        const string alias = "same-alias";
        const string operationId = "same-operation";
        await AddOwnerAndStateAsync(scopedFactory, ownerA, alias, operationId, "owner-a");
        await AddOwnerAndStateAsync(scopedFactory, ownerB, alias, operationId, "owner-b");

        var operations = new MailboxOperationService(scopedFactory);
        Assert.Contains("\"status\":\"confirmed-dry-run\"",
            await operations.ConfirmReviewAsync(ownerA, operationId, alias, dryRun: true));

        await using (var db = await scopedFactory.CreateDbContextAsync(ownerA))
        {
            Assert.Equal(1, await db.MailboxAccounts.Where(account => account.Alias == alias).ExecuteDeleteAsync());
            Assert.Empty(await db.PreparedMailboxOperations.ToListAsync());
        }

        Assert.Contains("\"status\":\"not-found\"",
            await operations.ConfirmReviewAsync(ownerA, operationId, alias, dryRun: false));
        Assert.Contains("\"status\":\"mailbox-not-found\"", operations.PrepareReview(ownerA, alias, "Inbox", 0));
        Assert.Contains("\"status\":\"confirmed-dry-run\"",
            await operations.ConfirmReviewAsync(ownerB, operationId, alias, dryRun: true));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task KnownEnsureCreatedBaselineIsResetBeforeOwnerScopedMigration()
    {
        await using var testDatabase = await PostgresTestDatabase.CreateAsync();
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

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UnknownPartialEnsureCreatedSchemaIsLeftUntouched()
    {
        await using var testDatabase = await PostgresTestDatabase.CreateAsync();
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

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData("CREATE TABLE owners (marker text); INSERT INTO owners VALUES ('synthetic');",
        "EXISTS (SELECT 1 FROM owners WHERE marker = 'synthetic')")]
    [InlineData("CREATE TABLE data_protection_keys (marker text); INSERT INTO data_protection_keys VALUES ('synthetic');",
        "EXISTS (SELECT 1 FROM data_protection_keys WHERE marker = 'synthetic')")]
    [InlineData("CREATE TYPE owners AS ENUM ('synthetic');", "to_regtype('owners') IS NOT NULL")]
    public async Task MixedBaselineKeepsLegacyTablesAndData(string createExtraObject, string extraObjectStillExists)
    {
        await using var testDatabase = await PostgresTestDatabase.CreateAsync();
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

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ConcurrentBootstrapsWaitOnDatabaseLockBeforeResetAndMigrate()
    {
        await using var testDatabase = await PostgresTestDatabase.CreateAsync();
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

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DataProtectionPersistsOnlyWrappedKeysAndDecryptsAcrossInstances()
    {
        await using var testDatabase = await PostgresTestDatabase.CreateAsync();
        var dbFactory = testDatabase.CreateContextFactory();
        await MigrateAsync(dbFactory);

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

            const string purpose = "synthetic-test-purpose";
            const string payload = "synthetic protected payload";
            string ciphertext;
            using (var first = CreateDataProtectionProvider(dbFactory, configuration))
            {
                ciphertext = first.GetRequiredService<IDataProtectionProvider>().CreateProtector(purpose).Protect(payload);
            }

            await using var db = dbFactory.CreateDbContext();
            var key = XElement.Parse((await db.DataProtectionKeys.SingleAsync()).Xml);
            Assert.Contains(key.Descendants(), element => element.Name.LocalName == "encryptedSecret");
            Assert.DoesNotContain(key.Descendants(), element => element.Name.LocalName == "masterKey");

            using var second = CreateDataProtectionProvider(testDatabase.CreateContextFactory(), configuration);
            var protector = second.GetRequiredService<IDataProtectionProvider>().CreateProtector(purpose);
            Assert.Equal(payload, protector.Unprotect(ciphertext));
        }
        finally
        {
            File.Delete(certificatePath);
            directory.Delete();
        }
    }

    [Fact]
    public void DataProtectionRequiresCertificateOutsideDevelopment()
    {
        var configuration = new ConfigurationBuilder().Build();
        var exception = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddPostgresDataProtection(configuration, isDevelopment: false));
        Assert.Contains("DataProtection:CertificatePath", exception.Message);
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
        OwnerScopedDbContextFactory factory,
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

internal sealed class PostgresTestDatabase : IAsyncDisposable
{
    private readonly string _adminConnectionString;

    private PostgresTestDatabase(string databaseName, string adminConnectionString, string connectionString)
    {
        DatabaseName = databaseName;
        _adminConnectionString = adminConnectionString;
        ConnectionString = connectionString;
    }

    public string DatabaseName { get; }

    public string ConnectionString { get; }

    public static async Task<PostgresTestDatabase> CreateAsync()
    {
        var configuredConnectionString = Environment.GetEnvironmentVariable("TAYOS_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(configuredConnectionString))
        {
            throw new InvalidOperationException(
                "Set TAYOS_TEST_POSTGRES to a disposable local PostgreSQL connection before running persistence integration tests.");
        }

        var adminBuilder = new NpgsqlConnectionStringBuilder(configuredConnectionString)
        {
            Database = "postgres",
            Pooling = false
        };
        if (!System.Net.IPAddress.TryParse(adminBuilder.Host, out var address) || !System.Net.IPAddress.IsLoopback(address))
        {
            if (!string.Equals(adminBuilder.Host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Persistence integration tests only accept a loopback PostgreSQL host.");
            }
        }

        var databaseName = $"tayos_test_{Guid.NewGuid():N}";
        await using (var connection = new NpgsqlConnection(adminBuilder.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", connection);
            await command.ExecuteNonQueryAsync();
        }

        var testBuilder = new NpgsqlConnectionStringBuilder(configuredConnectionString)
        {
            Database = databaseName,
            Pooling = false
        };
        return new PostgresTestDatabase(databaseName, adminBuilder.ConnectionString, testBuilder.ConnectionString);
    }

    public IDbContextFactory<TayOsDbContext> CreateContextFactory(params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<TayOsDbContext>()
            .UseNpgsql(ConnectionString);
        if (interceptors.Length > 0)
        {
            builder.AddInterceptors(interceptors);
        }
        return new TestDbContextFactory(builder.Options);
    }

    public async ValueTask DisposeAsync()
    {
        await using var connection = new NpgsqlConnection(_adminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{DatabaseName}\" WITH (FORCE)", connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class TestDbContextFactory(DbContextOptions<TayOsDbContext> options)
        : IDbContextFactory<TayOsDbContext>
    {
        public TayOsDbContext CreateDbContext() => new(options);

        public Task<TayOsDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(CreateDbContext());
        }
    }
}
