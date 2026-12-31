using Microsoft.EntityFrameworkCore;
using Npgsql;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

/// <summary>The owner row lock that <see cref="OwnerContexts.CreateOwnerLockedAsync"/> holds for its transaction.</summary>
[Collection(AppHostCollection.Name)]
public sealed class OwnerLockTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task AnOwnerLockedContextBlocksThatOwnerButNotOtherOwners()
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var contexts = new OwnerContexts(factory);
        var users = new AppUserStore(factory, TimeProvider.System);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);

        // Act
        await using var locked = await contexts.CreateOwnerLockedAsync(alice, default);

        // Assert
        Assert.NotNull(locked.Db.Database.CurrentTransaction);
        Assert.False(await TryLockAsync(factory, alice));
        Assert.True(await TryLockAsync(factory, bob));
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommittingOrDisposingReleasesTheOwnerLock(bool commit)
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var contexts = new OwnerContexts(factory);
        var alice = await new AppUserStore(factory, TimeProvider.System).ResolveAsync("https://login.example.test", "alice", null, default);
        await using var locked = await contexts.CreateOwnerLockedAsync(alice, default);

        // Act
        if (commit)
        {
            await locked.CommitAsync(default);
        }
        else
        {
            await locked.DisposeAsync();
        }

        // Assert
        Assert.True(await TryLockAsync(factory, alice));
    }

    [PostgresFact]
    public async Task DisposingWithoutCommittingRollsBackTheWrites()
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var contexts = new OwnerContexts(factory);
        var owner = await new AppUserStore(factory, TimeProvider.System).ResolveAsync("https://login.example.test", "alice", null, default);
        var connection = new AccountConnection
        {
            OwnerId = owner, Alias = Guid.NewGuid().ToString("N"), DisplayName = "Synthetic", CreatedAtUtc = DateTimeOffset.UnixEpoch
        };
        var locked = await contexts.CreateOwnerLockedAsync(owner, default);
        locked.Db.AccountConnections.Add(connection);
        await locked.Db.SaveChangesAsync();

        // Act
        await locked.DisposeAsync();

        // Assert
        await using var db = await contexts.CreateDbContextAsync(owner);
        Assert.False(await db.AccountConnections.AnyAsync(c => c.Alias == connection.Alias));
    }

    [PostgresFact]
    public async Task AMissingOwnerIsRejected()
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        var contexts = new OwnerContexts(database.CreateContextFactory());

        // Act & Assert
        await Assert.ThrowsAsync<OwnerMissingException>(() => contexts.CreateOwnerLockedAsync(Guid.NewGuid(), default));
    }

    // Takes the owner's row lock without waiting, as a concurrent owner-locked change would, and releases it at once.
    private static async Task<bool> TryLockAsync(IDbContextFactory<TayOsDbContext> factory, Guid ownerId)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            await db.Database.SqlQuery<Guid>($"""SELECT "Id" AS "Value" FROM owners WHERE "Id" = {ownerId} FOR UPDATE NOWAIT""")
                .ToListAsync();
            return true;
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            return false;
        }
    }
}
