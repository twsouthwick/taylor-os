using Microsoft.EntityFrameworkCore;
using Xunit;

namespace TayOs.Data.Tests;

[Trait("Category", "Unit")]
public sealed class OwnerScopeTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SavingIsRejectedWithoutTheOwnerOfTheRows(bool scoped, bool addRow)
    {
        // Arrange
        var (owner, other) = (Guid.NewGuid(), Guid.NewGuid());
        // No server is contacted: the owner check runs before any SQL is sent.
        await using var db = new TayOsDbContext(new DbContextOptionsBuilder<TayOsDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=taylordb").Options);
        if (scoped)
        {
            db.SetOwner(owner);
        }
        if (addRow)
        {
            db.AccountConnections.Add(new AccountConnection { OwnerId = other, Alias = "cross-owner-write", CreatedAtUtc = DateTimeOffset.UnixEpoch });
        }

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }
}
