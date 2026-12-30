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
    public async Task TheMigratorCreatesThePluginsTablesAfterThePlatformAndScopesThemToTheOwner()
    {
        await using var testDatabase = await postgres.CreateEmptyAsync();
        var dbFactory = testDatabase.CreateContextFactory([new TestPlugin()]);
        var builder = Host.CreateApplicationBuilder();
        var services = builder.Services;
        services.AddLogging();
        services.AddSingleton(dbFactory);
        builder.TayOs.AddDbModelPlugin<TestPlugin>();
        services.AddPostgresDatabaseMigrator();
        services.AddPostgresPluginMigrations<PluginMigrationsDbContext<TestPlugin>>(
            TestPlugin.PluginName, typeof(TestPluginDesignFactory).Assembly.FullName);
        await using (var provider = services.BuildServiceProvider())
        {
            await provider.GetServices<IHostedService>().OfType<DatabaseMigrator>().Single().StartingAsync(default);
        }

        await using (var connection = new NpgsqlConnection(testDatabase.ConnectionString))
        {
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

        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var contexts = new OwnerContexts(dbFactory);
        foreach (var owner in new[] { alice, bob })
        {
            await using var db = await contexts.CreateDbContextAsync(owner);
            db.Owners.Add(new OwnerRecord { Id = owner, CreatedAtUtc = CreatedAt });
            db.AccountConnections.Add(new AccountConnection { Alias = "personal", CreatedAtUtc = CreatedAt });
            await db.SaveChangesAsync();
        }

        await using (var user = await contexts.For(alice).CreateDbContextAsync())
        {
            // The owner is set on the new row, as for platform entities.
            user.TestPluginNotes.Add(new TestPluginNote { Id = Guid.NewGuid(), ConnectionAlias = "personal", Text = "alice's note" });
            await user.SaveChangesAsync();
        }

        await using (var aliceDb = await contexts.CreateDbContextAsync(alice))
        {
            var note = Assert.Single(await aliceDb.TestPluginNotes.ToListAsync());
            Assert.Equal((alice, "alice's note"), (note.OwnerId, note.Text));
        }

        var bobsNote = new TestPluginNote { Id = Guid.NewGuid(), ConnectionAlias = "personal", Text = "bob's note" };
        await using (var bobDb = await contexts.For(bob).CreateDbContextAsync())
        {
            Assert.Empty(await bobDb.TestPluginNotes.ToListAsync());
            bobDb.TestPluginNotes.Add(bobsNote);
            await bobDb.SaveChangesAsync();
        }

        // A detached note with Bob's key but Alice's owner changes no row in Alice's context.
        await using (var aliceDb = await contexts.For(alice).CreateDbContextAsync())
        {
            aliceDb.TestPluginNotes.Update(new TestPluginNote { Id = bobsNote.Id, OwnerId = alice, ConnectionAlias = "personal", Text = "changed" });
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => aliceDb.SaveChangesAsync());
        }
        await using (var aliceDb = await contexts.For(alice).CreateDbContextAsync())
        {
            aliceDb.TestPluginNotes.Remove(new TestPluginNote { Id = bobsNote.Id, OwnerId = alice, ConnectionAlias = "personal", Text = "" });
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => aliceDb.SaveChangesAsync());
        }
        await using (var bobDb = await contexts.CreateDbContextAsync(bob))
        {
            Assert.Equal("bob's note", Assert.Single(await bobDb.TestPluginNotes.ToListAsync()).Text);
        }
    }

    [PostgresFact]
    public async Task ARowLockedForUpdateIsTheOwnersAndBlocksOtherWritersUntilItsSaved()
    {
        // Arrange
        await using var testDatabase = await postgres.CreateEmptyAsync();
        var dbFactory = testDatabase.CreateContextFactory([new TestPlugin()]);
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddLogging().AddSingleton(dbFactory).AddPostgresDatabaseMigrator();
        builder.TayOs.AddDbModelPlugin<TestPlugin>();
        builder.Services.AddPostgresPluginMigrations<PluginMigrationsDbContext<TestPlugin>>(
            TestPlugin.PluginName, typeof(TestPluginDesignFactory).Assembly.FullName);
        await using (var provider = builder.Services.BuildServiceProvider())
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
}
