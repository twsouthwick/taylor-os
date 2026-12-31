namespace TayOs.Photos;

/// <summary>Links that open a provider's own photo app. They never contact the provider.</summary>
public interface IPhotoLinks
{
    /// <summary>The https link that opens the photo in the provider's own app, or null when there is no such link.</summary>
    Uri? WebLink(string photoKey);

    /// <summary>The https link that opens the album in the provider's own app, or null when there is no such link.</summary>
    Uri? AlbumLink(string albumId);
}

/// <summary>An album: the provider's opaque ID, its name, how many photos it holds and the key of its cover photo.</summary>
public sealed record PhotoAlbum(string Id, string Name, int PhotoCount, string? CoverKey = null);

public enum PhotoKind { Photo, Video }

/// <summary>
/// A photo or video in an album or the library: the provider's opaque image key, its kind, the date it was taken and an
/// optional placeholder. It never holds bytes, a URL, people, places or other metadata.
/// </summary>
public sealed record PhotoItem(string Key, PhotoKind Kind, DateOnly? TakenOn = null, string? Placeholder = null);

/// <summary>Photos newest first, and the provider's opaque cursor for the next page, or null after the last page.</summary>
public sealed record PhotoPage(IReadOnlyList<PhotoItem> Items, string? NextCursor);

/// <summary>What a page is read from: the recent library, or one album.</summary>
public sealed record PhotoCollection
{
    private PhotoCollection(string? albumId) => AlbumId = albumId;

    public static PhotoCollection Recent { get; } = new((string?)null);

    public static PhotoCollection Album(string albumId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(albumId);
        return new(albumId);
    }

    /// <summary>The album's ID, or null for the recent library.</summary>
    public string? AlbumId { get; }
}

/// <summary>
/// Reads an account's albums and photos on demand. Providers return only the fields of <see cref="PhotoAlbum"/> and
/// <see cref="PhotoItem"/>; they never return people, places or other photo metadata, and skip locked, hidden and trashed
/// photos.
/// </summary>
public interface IPhotoLibraryFeature : IPhotoLinks
{
    /// <exception cref="Accounts.AccountProviderException">The provider failed or rejected the credential.</exception>
    Task<IReadOnlyList<PhotoAlbum>> ListAlbumsAsync(CancellationToken ct);

    /// <summary>Up to <paramref name="size"/> photos of <paramref name="collection"/> after <paramref name="cursor"/>.</summary>
    /// <exception cref="Accounts.AccountProviderException">The provider failed or rejected the credential.</exception>
    Task<PhotoPage> ReadPageAsync(PhotoCollection collection, string? cursor, int size, CancellationToken ct);
}

/// <summary>An owner's account whose provider can read a photo library.</summary>
public sealed record PhotoLibraryAccount(string Alias, string DisplayName, string ProviderLabel);

public enum PhotoLibraryFailure
{
    /// <summary>The server couldn't be reached or returned something unexpected.</summary>
    Unavailable,

    /// <summary>The server rejected the saved credentials.</summary>
    Reconnect,

    /// <summary>The server asked for fewer requests.</summary>
    Throttled,

    /// <summary>The owner has no such account with Photos read access, or the album doesn't exist.</summary>
    NotFound,
}

/// <summary>A library read failed. It carries only the outcome, never the provider's response.</summary>
public sealed class PhotoLibraryException(PhotoLibraryFailure failure)
    : Exception($"The photo library read failed: {failure}.")
{
    public PhotoLibraryFailure Failure { get; } = failure;
}

/// <summary>
/// The opened owner's photo libraries, read on demand. Albums and pages are kept briefly in the owner's encrypted shared
/// cache under the account's current connection; nothing else is saved.
/// </summary>
public interface IUserPhotoLibrary
{
    /// <summary>The owner's accounts with Photos read access whose provider binds <see cref="IPhotoLibraryFeature"/>.</summary>
    Task<IReadOnlyList<PhotoLibraryAccount>> ReadAccountsAsync(CancellationToken ct);

    /// <summary>The account's albums by name, at most <see cref="PhotoLibraryLimits.MaxAlbums"/>.</summary>
    /// <exception cref="PhotoLibraryException">The account isn't readable or its server failed.</exception>
    Task<IReadOnlyList<PhotoAlbum>> ReadAlbumsAsync(string alias, CancellationToken ct);

    /// <summary>One page of <see cref="PhotoLibraryLimits.PageSize"/> photos after <paramref name="cursor"/>.</summary>
    /// <exception cref="PhotoLibraryException">The account isn't readable, the cursor is invalid or the server failed.</exception>
    Task<PhotoPage> ReadPageAsync(string alias, PhotoCollection collection, string? cursor, CancellationToken ct);

    /// <summary>The account's links, or null when it isn't readable.</summary>
    Task<IPhotoLinks?> ReadLinksAsync(string alias, CancellationToken ct);

    /// <summary>Drops the account's cached albums and the first page of <paramref name="collection"/>, so they're read again.</summary>
    Task ForgetAsync(string alias, PhotoCollection collection, CancellationToken ct);
}

public static class PhotoLibraryLimits
{
    /// <summary>Photos read per request.</summary>
    public const int PageSize = 60;

    /// <summary>The most pages a pane reads from one collection.</summary>
    public const int MaxPages = 50;

    /// <summary>The most photos a pane shows from one collection.</summary>
    public const int MaxPhotos = PageSize * MaxPages;

    public const int MaxAlbums = 500;
    public const int MaxAlbumNameLength = 200;
    public const int MaxAlbumIdLength = 64;
    public const int MaxCursorLength = 512;

    /// <summary>How long albums and pages stay in the shared cache.</summary>
    public static TimeSpan CacheTimeToLive { get; } = TimeSpan.FromMinutes(5);

    /// <summary>Whether <paramref name="cursor"/> is a printable ASCII token the provider could have issued.</summary>
    public static bool IsCursor(string? cursor) =>
        cursor is { Length: > 0 and <= MaxCursorLength } && cursor.All(c => c is > ' ' and < (char)127);

    public static bool IsAlbumId(string? id) =>
        id is { Length: > 0 and <= MaxAlbumIdLength } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
