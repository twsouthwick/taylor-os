using Microsoft.EntityFrameworkCore;

namespace TayOs.Data;

/// <summary>
/// One key of the shared ring that signs private image handles. Its secret is protected at rest with Data Protection; the
/// ID is the key's rotation period, so every replica agrees on which key signs.
/// </summary>
internal sealed class ImageHandleKeyRecord
{
    public int Id { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }

    public byte[] ProtectedKey { get; set; } = default!;
}

/// <summary>The shared image handle keys. Owners never see them.</summary>
internal interface IImageHandleKeyStore
{
    /// <summary>The keys with an ID of at least <paramref name="minimumId"/>, in ID order.</summary>
    Task<IReadOnlyList<ImageHandleKeyRecord>> ReadAsync(int minimumId, CancellationToken ct);

    /// <summary>Adds the key unless one with its ID exists. Returns whether this one was added.</summary>
    Task<bool> TryAddAsync(ImageHandleKeyRecord key, CancellationToken ct);

    /// <summary>Deletes the keys with an ID below <paramref name="minimumId"/>.</summary>
    Task PruneAsync(int minimumId, CancellationToken ct);
}

/// <summary>Reads and adds the shared image handle keys from a system scope.</summary>
internal sealed class ImageHandleKeyStore(IServiceScopeFactory scopes) : IImageHandleKeyStore
{
    public async Task<IReadOnlyList<ImageHandleKeyRecord>> ReadAsync(int minimumId, CancellationToken ct)
    {
        await using var scope = await scopes.CreateSystemScopeAsync();
        await using var db = await Factory(scope).CreateDbContextAsync(ct);
        return await db.ImageHandleKeys.AsNoTracking().Where(key => key.Id >= minimumId).OrderBy(key => key.Id).ToListAsync(ct);
    }

    // Replicas race to add the same period's key; the first insert wins and the others read it back.
    public async Task<bool> TryAddAsync(ImageHandleKeyRecord key, CancellationToken ct)
    {
        await using var scope = await scopes.CreateSystemScopeAsync();
        await using var db = await Factory(scope).CreateDbContextAsync(ct);
        return await db.StoreImageHandleKeyAsync(key, ct) == 1;
    }

    public async Task PruneAsync(int minimumId, CancellationToken ct)
    {
        await using var scope = await scopes.CreateSystemScopeAsync();
        await using var db = await Factory(scope).CreateDbContextAsync(ct);
        await db.ImageHandleKeys.Where(key => key.Id < minimumId).ExecuteDeleteAsync(ct);
    }

    private static IDbContextFactory<TayOsDbContext> Factory(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IDbContextFactory<TayOsDbContext>>();
}
