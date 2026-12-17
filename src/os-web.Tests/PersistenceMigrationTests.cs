using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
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

        var operationService = new MailboxOperationService(
            new MailboxAuthService(new ConfigurationBuilder().Build()),
            scopedFactory);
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
        Assert.Single(await migratedContext.Database.GetAppliedMigrationsAsync());
    }

    [Fact]
    public async Task KnownEnsureCreatedBaselineIsResetBeforeOwnerScopedMigration()
    {
        await using var testDatabase = await PostgresTestDatabase.CreateAsync();
        await CreateLegacyEnsureCreatedSchemaAsync(testDatabase.ConnectionString);

        var dbFactory = testDatabase.CreateContextFactory();
        await MigrateAsync(dbFactory);

        await using var ownerContext = dbFactory.CreateDbContext();
        Assert.Empty(await ownerContext.MailboxAccounts.IgnoreQueryFilters().ToListAsync());
        Assert.Empty(await ownerContext.PreparedMailboxOperations.IgnoreQueryFilters().ToListAsync());
        Assert.Single(await ownerContext.Database.GetAppliedMigrationsAsync());

        var tableNames = await ReadTableNamesAsync(testDatabase.ConnectionString);
        Assert.Contains("owners", tableNames);
        Assert.Contains("data_protection_keys", tableNames);
        Assert.DoesNotContain("legacy_mailbox_accounts", tableNames);
    }

    [Fact]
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

        var dbFactory = testDatabase.CreateContextFactory();
        await using var db = dbFactory.CreateDbContext();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EnsureCreatedDatabaseUpgrader.ResetUnownedEnsureCreatedSchemaAsync(db, NullLogger.Instance));

        await using var verifyConnection = new NpgsqlConnection(testDatabase.ConnectionString);
        await verifyConnection.OpenAsync();
        await using var verifyCommand = new NpgsqlCommand("SELECT \"Alias\" FROM mailbox_accounts", verifyConnection);
        Assert.Equal("synthetic", await verifyCommand.ExecuteScalarAsync());
    }

    [Fact]
    public async Task DataProtectionXmlRepositoryPersistsKeysAcrossInstances()
    {
        await using var testDatabase = await PostgresTestDatabase.CreateAsync();
        var dbFactory = testDatabase.CreateContextFactory();
        await MigrateAsync(dbFactory);

        using var firstServiceProvider = CreateDataProtectionProvider(dbFactory);
        var protector = firstServiceProvider.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("synthetic-test-purpose");
        var ciphertext = protector.Protect("synthetic protected payload");

        using var secondServiceProvider = CreateDataProtectionProvider(testDatabase.CreateContextFactory());
        var reopenedProtector = secondServiceProvider.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("synthetic-test-purpose");
        Assert.NotEqual("synthetic protected payload", ciphertext);
        Assert.Equal("synthetic protected payload", reopenedProtector.Unprotect(ciphertext));

        await using var db = dbFactory.CreateDbContext();
        Assert.NotEmpty(await db.DataProtectionKeys.ToListAsync());
    }

    private static ServiceProvider CreateDataProtectionProvider(IDbContextFactory<TayOsDbContext> dbFactory)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(dbFactory);
        services.AddSingleton<IXmlRepository, PostgresXmlRepository>();
        services.AddDataProtection();
        services.AddOptions<KeyManagementOptions>()
            .Configure<IXmlRepository>((options, xmlRepository) => options.XmlRepository = xmlRepository);
        return services.BuildServiceProvider();
    }

    private static async Task MigrateAsync(IDbContextFactory<TayOsDbContext> dbFactory)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await EnsureCreatedDatabaseUpgrader.ResetUnownedEnsureCreatedSchemaAsync(db, NullLogger.Instance);
        await db.Database.MigrateAsync();
    }

    private static async Task AddOwnerAndStateAsync(
        OwnerScopedDbContextFactory factory,
        Guid ownerId,
        string alias,
        string operationId,
        string displayName)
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

    public IDbContextFactory<TayOsDbContext> CreateContextFactory()
    {
        var options = new DbContextOptionsBuilder<TayOsDbContext>()
            .UseNpgsql(ConnectionString)
            .Options;
        return new TestDbContextFactory(options);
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
