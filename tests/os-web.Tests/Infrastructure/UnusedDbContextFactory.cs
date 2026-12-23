using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Tests;

/// <summary>Fails any attempt to open a database, so a unit test proves a store rejected input before persisting.</summary>
internal sealed class UnusedDbContextFactory : IDbContextFactory<TayOsDbContext>
{
    public int Attempts { get; private set; }

    public TayOsDbContext CreateDbContext()
    {
        Attempts++;
        throw new InvalidOperationException("Unit tests never open a database.");
    }

    public Task<TayOsDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(CreateDbContext());
}
