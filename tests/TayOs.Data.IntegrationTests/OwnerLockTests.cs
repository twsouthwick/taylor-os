using Microsoft.EntityFrameworkCore;
using Npgsql;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

/// <summary>The owner row lock that <see cref="OwnerScopedDbContextFactory.CreateOwnerLockedAsync"/> holds for its transaction.</summary>
[Collection(AppHostCollection.Name)]
public sealed class OwnerLockTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task TheOwnerStaysLockedUntilTheTransactionEndsAndOtherOwnersAreNotBlocked()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var contexts = new OwnerScopedDbContextFactory(factory);
        var users = new AppUserStore(factory, TimeProvider.System);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);

        await using (var locked = await contexts.CreateOwnerLockedAsync(alice, default))
        {
            Assert.NotNull(locked.Db.Database.CurrentTransaction);
            Assert.False(await TryLockAsync(factory, alice));
            Assert.True(await TryLockAsync(factory, bob));
        }
        Assert.True(await TryLockAsync(factory, alice));

        await using (var locked = await contexts.CreateOwnerLockedAsync(alice, default))
        {
            await locked.CommitAsync(default);
            Assert.True(await TryLockAsync(factory, alice));
        }
    }

    [PostgresFact]
    public async Task DisposingWithoutCommittingRollsBackTheWrites()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var contexts = new OwnerScopedDbContextFactory(factory);
        var owner = await new AppUserStore(factory, TimeProvider.System).ResolveAsync("https://login.example.test", "alice", null, default);
        var instruction = new CleanupInstruction
        {
            OwnerId = owner, Id = Guid.NewGuid(), Name = "Receipts", Text = "Archive receipts.", CreatedAtUtc = DateTimeOffset.UnixEpoch
        };

        await using (var locked = await contexts.CreateOwnerLockedAsync(owner, default))
        {
            locked.Db.CleanupInstructions.Add(instruction);
            await locked.Db.SaveChangesAsync();
        }

        await using var db = await contexts.CreateDbContextAsync(owner);
        Assert.False(await db.CleanupInstructions.AnyAsync(i => i.Id == instruction.Id));
    }

    [PostgresFact]
    public async Task AMissingOwnerIsRejected()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var contexts = new OwnerScopedDbContextFactory(database.CreateContextFactory());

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
