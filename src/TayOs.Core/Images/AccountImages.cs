using System.Text.Json.Serialization;

namespace TayOs.Images;

/// <summary>A server-generated rendition of a provider image. There is deliberately no original.</summary>
public enum ImageVariant
{
    Thumbnail,
    Preview,
}

/// <summary>
/// A provider's reference to one of an account's images: its opaque key, the rendition to show and an optional
/// placeholder to show while it loads. It never holds bytes or a URL.
/// </summary>
public sealed record ImageRef
{
    public const int MaxKeyLength = 200;
    public const int MaxPlaceholderLength = 64;

    /// <exception cref="ArgumentException">The key or placeholder is empty, too long or holds unsupported characters.</exception>
    [JsonConstructor]
    public ImageRef(string key, ImageVariant variant = ImageVariant.Thumbnail, string? placeholder = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length is 0 or > MaxKeyLength || key.Any(char.IsControl) || key.Any(char.IsWhiteSpace))
            throw new ArgumentException($"An image key is 1-{MaxKeyLength} characters without spaces or control characters.", nameof(key));
        if (!Enum.IsDefined(variant))
            throw new ArgumentOutOfRangeException(nameof(variant));
        if (placeholder is not null && (placeholder.Length is 0 or > MaxPlaceholderLength
            || !placeholder.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=' or '-' or '_')))
            throw new ArgumentException($"A placeholder is 1-{MaxPlaceholderLength} base64 characters.", nameof(placeholder));

        (Key, Variant, Placeholder) = (key, variant, placeholder);
    }

    public string Key { get; }
    public ImageVariant Variant { get; }
    public string? Placeholder { get; }
}

/// <summary>
/// One of the owner's images from a connected account, as cards and Today editions save it: the account alias and the
/// provider's reference, never bytes or a resolved URL. It resolves only for the owner who holds the account.
/// </summary>
public sealed record AccountImageReference
{
    public const int MaxAliasLength = 128;
    public const int MaxAltTextLength = 500;

    /// <exception cref="ArgumentException">The alias or alt text is empty, too long or holds control characters.</exception>
    [JsonConstructor]
    public AccountImageReference(string accountAlias, ImageRef image, string altText)
    {
        ArgumentNullException.ThrowIfNull(accountAlias);
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(altText);
        if (accountAlias.Length is 0 or > MaxAliasLength || accountAlias.Any(char.IsControl) || accountAlias.Any(char.IsWhiteSpace))
            throw new ArgumentException($"An account alias is 1-{MaxAliasLength} characters without spaces.", nameof(accountAlias));
        if (string.IsNullOrWhiteSpace(altText) || altText.Length > MaxAltTextLength || altText.Any(char.IsControl))
            throw new ArgumentException($"Alt text is 1-{MaxAltTextLength} characters without control characters.", nameof(altText));

        (AccountAlias, Image, AltText) = (accountAlias, image, altText);
    }

    public string AccountAlias { get; }
    public ImageRef Image { get; }
    public string AltText { get; }
}

/// <summary>An image's undecoded bytes as the provider returned them, with the type it declared.</summary>
public sealed class AccountImageContent(Stream content, string? declaredType) : IAsyncDisposable
{
    public Stream Content { get; } = content ?? throw new ArgumentNullException(nameof(content));

    /// <summary>The provider's media type. Untrusted: the host checks the bytes' signature instead.</summary>
    public string? DeclaredType { get; } = declaredType;

    /// <summary>The length the provider declared, if any. Untrusted: the host enforces its own limit while reading.</summary>
    public long? DeclaredLength { get; init; }

    public ValueTask DisposeAsync() => Content.DisposeAsync();
}

/// <summary>
/// Opens a server-generated thumbnail or preview of one of the account's images. A provider binds it on the account; only
/// the host's image endpoint reads it, so image bytes never reach modules, cards or agents.
/// </summary>
public interface IAccountImageFeature
{
    /// <summary>The image's rendition, or null when the provider has no such image.</summary>
    /// <exception cref="Accounts.AccountProviderException">The provider failed or rejected the credential.</exception>
    Task<AccountImageContent?> OpenAsync(ImageRef image, CancellationToken ct);
}

/// <summary>
/// The signed-in owner's links to their account images. Links are same-origin, owner-bound and stop working when the
/// account is reconnected or removed, or their signing key retires.
/// </summary>
public interface IAccountImageLinks
{
    const string RoutePrefix = "/images";

    /// <summary>
    /// The same-origin URL of <paramref name="image"/>, or null when the owner has no such account or its grant doesn't
    /// allow images.
    /// </summary>
    ValueTask<string?> GetUrlAsync(AccountImageReference image, CancellationToken ct);
}
