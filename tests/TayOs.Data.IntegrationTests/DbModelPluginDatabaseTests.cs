using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Testing.Plugin;
using TayOs.Testing.Postgres;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class DbModelPluginDatabaseTests(PostgresFixture postgres)
{
    // Rows are stamped with a fixed instant, so no assertion depends on the wall clock.
    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    [PostgresFact]
    public async Task TheMigratorCreatesThePluginsTablesInItsOwnSchemaWithItsOwnHistory()
    {
        // Arrange
        await using var testDatabase = await postgres.CreateEmptyAsync();
        var dbFactory = testDatabase.CreateContextFactory([new TestPlugin()]);
        await using var provider = MigratorServices(dbFactory).BuildServiceProvider();
        var migrator = provider.GetServices<IHostedService>().OfType<DatabaseMigrator>().Single();

        // Act
        await migrator.StartingAsync(default);

        // Assert
        await using var connection = new NpgsqlConnection(testDatabase.ConnectionString);
        await connection.OpenAsync();
        await using var tables = new NpgsqlCommand("""
            SELECT table_schema || '.' || table_name FROM information_schema.tables
            WHERE table_schema = 'test_plugin' ORDER BY table_name
            """, connection);
        var names = new List<string>();
        await using (var reader = await tables.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                names.Add(reader.GetString(0));
            }
        }
        Assert.Equal(["test_plugin.__ef_migrations_test_plugin", "test_plugin.test_plugin_notes"], names);
        await using var history = new NpgsqlCommand("""SELECT count(*) FROM test_plugin.__ef_migrations_test_plugin""", connection);
        Assert.Equal(1L, await history.ExecuteScalarAsync());
    }

    [PostgresFact]
    public async Task APluginRowTakesItsContextsOwnerAndIsHiddenFromOtherOwners()
    {
        // Arrange
        await using var testDatabase = await postgres.CreateEmptyAsync();
        var (contexts, alice, bob) = await MigrateWithOwnersAsync(testDatabase);
        await using var user = await contexts.For(alice).CreateDbContextAsync();
        user.TestPluginNotes.Add(new TestPluginNote { Id = Guid.NewGuid(), ConnectionAlias = "personal", Text = "alice's note" });

        // Act
        await user.SaveChangesAsync();

        // Assert
        await using var aliceDb = await contexts.CreateDbContextAsync(alice);
        var note = Assert.Single(await aliceDb.TestPluginNotes.ToListAsync());
        Assert.Equal((alice, "alice's note"), (note.OwnerId, note.Text));
        await using var bobDb = await contexts.For(bob).CreateDbContextAsync();
        Assert.Empty(await bobDb.TestPluginNotes.ToListAsync());
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADetachedPluginRowWithAnotherOwnersKeyChangesNothing(bool delete)
    {
        // Arrange
        await using var testDatabase = await postgres.CreateEmptyAsync();
        var (contexts, alice, bob) = await MigrateWithOwnersAsync(testDatabase);
        var bobsNote = new TestPluginNote { Id = Guid.NewGuid(), ConnectionAlias = "personal", Text = "bob's note" };
        await using (var bobDb = await contexts.For(bob).CreateDbContextAsync())
        {
            bobDb.TestPluginNotes.Add(bobsNote);
            await bobDb.SaveChangesAsync();
        }
        await using var aliceDb = await contexts.For(alice).CreateDbContextAsync();
        var detached = new TestPluginNote { Id = bobsNote.Id, OwnerId = alice, ConnectionAlias = "personal", Text = "changed" };
        if (delete)
        {
            aliceDb.TestPluginNotes.Remove(detached);
        }
        else
        {
            aliceDb.TestPluginNotes.Update(detached);
        }

        // Act
        var error = await Record.ExceptionAsync(() => aliceDb.SaveChangesAsync());

        // Assert
        Assert.IsType<DbUpdateConcurrencyException>(error);
        await using var after = await contexts.CreateDbContextAsync(bob);
        Assert.Equal("bob's note", Assert.Single(await after.TestPluginNotes.ToListAsync()).Text);
    }

    [PostgresFact]
    public async Task ARowLockedForUpdateIsTheOwnersAndBlocksOtherWritersUntilItsSaved()
    {
        // Arrange
        await using var testDatabase = await postgres.CreateEmptyAsync();
        var (contexts, alice, bob) = await MigrateWithOwnersAsync(testDatabase);
        var noteId = Guid.NewGuid();
        await using (var seed = await contexts.For(alice).CreateDbContextAsync())
        {
            seed.TestPluginNotes.Add(new TestPluginNote { Id = noteId, ConnectionAlias = "personal", Text = "alice's note" });
            await seed.SaveChangesAsync();
        }
        await using var db = await contexts.For(alice).CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync();

        // Act
        var locked = await db.RowLocks.FindForUpdateAsync<TestPluginNote, Guid>(db, noteId, default);

        // Assert
        var note = Assert.IsType<TestPluginNote>(locked);
        Assert.Equal("alice's note", note.Text);
        await using (var other = await contexts.For(bob).CreateDbContextAsync())
        await using (var otherTx = await other.Database.BeginTransactionAsync())
        {
            Assert.Null(await other.RowLocks.FindForUpdateAsync<TestPluginNote, Guid>(other, noteId, default));
            var error = await Assert.ThrowsAsync<PostgresException>(() => other.Database.ExecuteSqlAsync($"""
                SELECT "Id" FROM test_plugin.test_plugin_notes WHERE "OwnerId" = {alice} AND "Id" = {noteId}
                FOR UPDATE NOWAIT
                """));
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, error.SqlState);
        }
        note.Text = "changed under lock";
        Assert.Equal(1, await db.SaveChangesAsync());
        await tx.CommitAsync();
        await using var after = await contexts.CreateDbContextAsync(alice);
        Assert.Equal("changed under lock", (await after.TestPluginNotes.SingleAsync()).Text);
    }

    private static IServiceCollection MigratorServices(IDbContextFactory<TayOsDbContext> dbFactory)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddLogging().AddSingleton(dbFactory).AddPostgresDatabaseMigrator();
        builder.TayOs.AddDbModelPlugin<TestPlugin>();
        builder.Services.AddPostgresPluginMigrations<PluginMigrationsDbContext<TestPlugin>>(
            TestPlugin.PluginName, typeof(TestPluginDesignFactory).Assembly.FullName);
        return builder.Services;
    }

    /// <summary>Migrates the platform and the test plugin, then adds Alice and Bob, each with a "personal" connection.</summary>
    private static async Task<(OwnerContexts Contexts, Guid Alice, Guid Bob)> MigrateWithOwnersAsync(PostgresTestDatabase testDatabase)
    {
        var dbFactory = testDatabase.CreateContextFactory([new TestPlugin()]);
        await using (var provider = MigratorServices(dbFactory).BuildServiceProvider())
        {
            await provider.GetServices<IHostedService>().OfType<DatabaseMigrator>().Single().StartingAsync(default);
        }
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        var contexts = new OwnerContexts(dbFactory);
        foreach (var owner in new[] { alice, bob })
        {
            await using var seed = await contexts.CreateDbContextAsync(owner);
            seed.Owners.Add(new OwnerRecord { Id = owner, CreatedAtUtc = CreatedAt });
            seed.AccountConnections.Add(new AccountConnection { Alias = "personal", CreatedAtUtc = CreatedAt });
            await seed.SaveChangesAsync();
        }
        return (contexts, alice, bob);
    }
}
