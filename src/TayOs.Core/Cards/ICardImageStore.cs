namespace TayOs.Cards;

/// <summary>
/// Fetches approved card images on the server and caches their bytes, so the browser loads card images only from
/// Taylor OS and never from the source or the image proxy.
/// </summary>
public interface ICardImageStore
{
    const string RoutePrefix = "/cards/images";

    /// <summary>
    /// The same-origin URL of <paramref name="source"/>'s cached image, or <see langword="null"/> when
    /// <see cref="CardImagePolicy"/> blocks the source or the image can't be loaded.
    /// </summary>
    ValueTask<string?> LoadAsync(Uri source, CancellationToken ct);
}
