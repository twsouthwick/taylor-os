using Microsoft.AspNetCore.Components;
using TayOs.Images;
using TayOs.Photos;

namespace TayOs.Components.Panes.Photos;

/// <summary>
/// The Photos module's on-demand library reads, adapted for the Photos pane. Reads throw
/// <see cref="PhotoLibraryException"/> when the account isn't readable or its server fails.
/// </summary>
public interface IPhotosPaneInputs
{
    /// <summary>The owner's photo library accounts, and accounts that are connected without Photos access.</summary>
    Task<PhotosPaneData> ReadAccountsAsync(CancellationToken ct);

    Task<IReadOnlyList<PhotoAlbum>> ReadAlbumsAsync(string alias, CancellationToken ct);

    Task<PhotoPage> ReadPageAsync(string alias, PhotoCollection collection, string? cursor, CancellationToken ct);

    /// <summary>The account's https links into its own photo app, or null when it isn't readable.</summary>
    Task<IPhotoLinks?> ReadLinksAsync(string alias, CancellationToken ct);

    /// <summary>Forgets the account's cached albums and the first page of <paramref name="collection"/>.</summary>
    Task RefreshAsync(string alias, PhotoCollection collection, CancellationToken ct);
}

public sealed record PhotosPaneData(IReadOnlyList<PhotoLibraryAccount> Accounts, IReadOnlyList<PaneAccessGap> MissingAccess);

/// <summary>One choice in a titled list, such as an album or an account. The selected choice is marked current.</summary>
public sealed record PhotoChoice(string Key, string Title, string? Detail, bool Selected, EventCallback Select);

public sealed record PhotoChoicesModel(string Title, string HeadingId, IReadOnlyList<PhotoChoice> Choices);

/// <summary>
/// A virtualized grid of thumbnails in rows of <see cref="PhotoGridModel.Columns"/>. <see cref="LoadRows"/> reads further
/// pages on demand as rows scroll into view; <see cref="Key"/> changes when the collection changes, so the grid starts over,
/// and <see cref="Revision"/> changes when a retry has read more photos, so the grid asks for its rows again in place.
/// </summary>
public sealed record PhotoGridModel(string Key, string Title, string HeadingId, string AccountAlias,
    Func<int, int, CancellationToken, ValueTask<PhotoGridRows>> LoadRows, Func<PhotoItem, EventCallback> Open)
{
    public const int Columns = 4;

    public int Revision { get; init; }
}

/// <summary>Rows of up to <see cref="PhotoGridModel.Columns"/> items, and how many rows the grid has so far.</summary>
public sealed record PhotoGridRows(IReadOnlyList<IReadOnlyList<PhotoItem>> Rows, int TotalRows);

/// <summary>One photo's preview rendition, its caption, an optional https link into the provider's app and a way back.</summary>
public sealed record PhotoPreviewModel(AccountImageReference Image, string Caption, PhotoKind Kind, Uri? Link, string LinkText,
    PaneButton Close);

public static class PhotoCaptions
{
    /// <summary>Alt text and captions name only the kind of item and the date it was taken.</summary>
    public static string Describe(PhotoItem item) =>
        (item.Kind == PhotoKind.Video ? "Video" : "Photo")
        + (item.TakenOn is { } date
            ? " from " + date.ToString("MMMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture)
            : "");
}
