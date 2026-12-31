using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TayOs.Accounts;
using TayOs.Services;

namespace TayOs.Photos;

/// <summary>
/// The owner's <see cref="IUserPhotoLibrary"/>: reads albums and pages of photos on demand from accounts with Photos read access. Results
/// are kept for <see cref="PhotoLibraryLimits.CacheTimeToLive"/> in the owner's encrypted shared cache, scoped to the
/// account's connection generation, so a reconnect or disconnect makes them unreachable. Nothing else is saved.
/// </summary>
internal sealed class UserPhotoLibrary(ITayOsUser user, IPhotoMemoryStore store, ISharedCache? cache) : IUserPhotoLibrary
{
    private const string AlbumsIdentifier = "albums";

    public async Task<IReadOnlyList<PhotoLibraryAccount>> ReadAccountsAsync(CancellationToken ct)
    {
        var accounts = new List<PhotoLibraryAccount>();
        foreach (var readable in await store.ReadAccountsAsync(ct))
        {
            if (await user.ReadAccountAsync(readable.Alias, ct) is { } account && account.Features.Get<IPhotoLibraryFeature>() is not null)
                accounts.Add(new(account.Alias, PhotoText.Clean(account.DisplayName, PhotoLibraryLimits.MaxAlbumNameLength) ?? account.Alias,
                    account.Provider.Label));
        }
        return [.. accounts.OrderBy(account => account.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(account => account.Alias, StringComparer.Ordinal)];
    }

    public async Task<IReadOnlyList<PhotoAlbum>> ReadAlbumsAsync(string alias, CancellationToken ct)
    {
        var (account, library) = await BindAsync(alias, ct);
        return await ReadCachedAsync(account, AlbumsIdentifier,
            async token => Clean(await library.ListAlbumsAsync(token) ?? []), ct);
    }

    public async Task<PhotoPage> ReadPageAsync(string alias, PhotoCollection collection, string? cursor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(collection);
        if (cursor is not null && !PhotoLibraryLimits.IsCursor(cursor)
            || collection.AlbumId is { } albumId && !PhotoLibraryLimits.IsAlbumId(albumId))
            throw new PhotoLibraryException(PhotoLibraryFailure.NotFound);
        var (account, library) = await BindAsync(alias, ct);
        return await ReadCachedAsync(account, PageIdentifier(collection, cursor),
            async token => Clean(await library.ReadPageAsync(collection, cursor, PhotoLibraryLimits.PageSize, token)), ct);
    }

    public async Task<IPhotoLinks?> ReadLinksAsync(string alias, CancellationToken ct)
    {
        try
        {
            return (await BindAsync(alias, ct)).Library;
        }
        catch (PhotoLibraryException)
        {
            return null;
        }
    }

    public async Task ForgetAsync(string alias, PhotoCollection collection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(collection);
        if (cache is null || (await store.ReadAccountsAsync(ct)).FirstOrDefault(account => account.Alias == alias) is not { } readable)
            return;
        var scope = Scope(readable);
        await cache.RemoveAsync(CacheFeature.PhotoListing, scope.Scope, scope.Prefix + AlbumsIdentifier, ct);
        await cache.RemoveAsync(CacheFeature.PhotoListing, scope.Scope, scope.Prefix + PageIdentifier(collection, null), ct);
    }

    private async Task<(PhotoMemoryAccount Account, IPhotoLibraryFeature Library)> BindAsync(string alias, CancellationToken ct)
    {
        // Only accounts that still hold the Photos read grant are read; a revoked grant no longer binds the library.
        if ((await store.ReadAccountsAsync(ct)).FirstOrDefault(account => account.Alias == alias) is not { } readable
            || await user.ReadAccountAsync(alias, ct) is not { } account
            || account.Features.Get<IPhotoLibraryFeature>() is not { } library)
            throw new PhotoLibraryException(PhotoLibraryFailure.NotFound);
        return (readable, library);
    }

    private async Task<T> ReadCachedAsync<T>(PhotoMemoryAccount account, string identifier,
        Func<CancellationToken, Task<T>> read, CancellationToken ct)
    {
        if (cache is null)
            return await CallAsync(read, ct);
        var (scope, prefix) = Scope(account);
        return await cache.GetOrCreateAsync(CacheFeature.PhotoListing, scope, prefix + identifier,
            async token => await CallAsync(read, token), PhotoLibraryLimits.CacheTimeToLive, ct);
    }

    private static async Task<T> CallAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken ct)
    {
        try
        {
            return await read(ct);
        }
        catch (AccountProviderException ex)
        {
            // Provider exceptions can carry response data, so only the outcome is kept.
            throw new PhotoLibraryException(ex.Failure switch
            {
                AccountProviderFailure.ReconnectRequired => PhotoLibraryFailure.Reconnect,
                AccountProviderFailure.Throttled => PhotoLibraryFailure.Throttled,
                AccountProviderFailure.NotFound => PhotoLibraryFailure.NotFound,
                _ => PhotoLibraryFailure.Unavailable
            });
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new PhotoLibraryException(PhotoLibraryFailure.Unavailable);
        }
    }

    private (CacheScope Scope, string Prefix) Scope(PhotoMemoryAccount account)
    {
        var alias = account.Alias;
        if (alias.Length is > 0 and <= 64 && alias.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return (CacheScope.Connection(user.Id, alias, account.CacheGeneration), "");

        // Local aliases can contain separators, so they get a hashed partition and keep the alias in the identifier.
        var partition = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(alias)));
        return (CacheScope.Connection(user.Id, partition, account.CacheGeneration), $"{alias}:");
    }

    private static string PageIdentifier(PhotoCollection collection, string? cursor) =>
        $"page:{collection.AlbumId ?? "recent"}:{(cursor is null ? "first" : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(cursor))))}";

    internal static PhotoAlbum[] Clean(IReadOnlyList<PhotoAlbum> albums) =>
        [.. albums.Where(album => album is not null && PhotoLibraryLimits.IsAlbumId(album.Id))
            .Select(album => new PhotoAlbum(album.Id,
                PhotoText.Clean(album.Name, PhotoLibraryLimits.MaxAlbumNameLength) ?? "Untitled album",
                Math.Max(album.PhotoCount, 0),
                album.CoverKey is { } cover && PhotoMemoryLimits.IsValid(new(cover)) ? cover : null))
            .DistinctBy(album => album.Id, StringComparer.Ordinal)
            .OrderBy(album => album.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(album => album.Id, StringComparer.Ordinal)
            .Take(PhotoLibraryLimits.MaxAlbums)];

    internal static PhotoPage Clean(PhotoPage? page) =>
        page is null ? new([], null) : new(
            [.. (page.Items ?? []).Where(item => item is not null && Enum.IsDefined(item.Kind) && PhotoMemoryLimits.IsValid(new(item.Key)))
                .Select(item => item with { Placeholder = item.Placeholder is { } hash && PhotoMemoryLimits.IsPlaceholder(hash) ? hash : null })
                .DistinctBy(item => item.Key, StringComparer.Ordinal)
                .Take(PhotoLibraryLimits.PageSize)],
            PhotoLibraryLimits.IsCursor(page.NextCursor) ? page.NextCursor : null);
}

internal static class PhotoText
{
    /// <summary>Drops control and format characters and trims to <paramref name="max"/> characters. Empty text is null.</summary>
    public static string? Clean(string? text, int max)
    {
        if (text is null)
            return null;
        var clean = new string([.. text.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format)]).Trim();
        if (clean.Length > max)
            clean = clean[..(char.IsHighSurrogate(clean[max - 1]) ? max - 1 : max)].TrimEnd();
        return clean.Length == 0 ? null : clean;
    }
}
