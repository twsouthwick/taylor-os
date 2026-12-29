using System.Globalization;
using Microsoft.AspNetCore.Http.Features;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Mountains;

/// <summary>
/// A ski resort the owner saved. <paramref name="Elevation"/> is in metres. <paramref name="Link"/> is the resort's own
/// HTTPS conditions page, shown as a link and never fetched.
/// </summary>
public sealed record SavedSkiResort(long Id, string Name, double Latitude, double Longitude, double? Elevation, Uri? Link);

/// <summary>A resort to save: the owner's display name, the chosen place's location and an optional conditions link.</summary>
public sealed record NewSkiResort(string Name, double Latitude, double Longitude, double? Elevation, Uri? Link)
{
    public bool IsValid => SkiResortRules.IsValidName(Name) && Latitude is >= -90 and <= 90 && Longitude is >= -180 and <= 180
        && Elevation is null or (>= -500 and <= 9000) && (Link is null || SkiResortRules.IsValidLink(Link));
}

public enum AddSkiResortResult
{
    Added,
    LimitReached,
}

/// <summary>Validation shared by the store and the Settings tab.</summary>
public static class SkiResortRules
{
    public const int MaxNameLength = 80;
    public const int MaxLinkLength = 2048;

    /// <summary>Whether <paramref name="name"/>, trimmed, is 1 to <see cref="MaxNameLength"/> characters.</summary>
    public static bool IsValidName(string? name) => name?.Trim() is { Length: > 0 and <= MaxNameLength };

    /// <summary>
    /// Whether <paramref name="link"/> is an absolute HTTPS URL with a host and no user information, up to
    /// <see cref="MaxLinkLength"/> characters. The link is only shown, never fetched.
    /// </summary>
    public static bool IsValidLink(Uri link) => link.IsAbsoluteUri && link.Scheme == Uri.UriSchemeHttps
        && link.UserInfo.Length == 0 && link.Host.Length > 0 && link.AbsoluteUri.Length <= MaxLinkLength;

    /// <summary>Parses an optional conditions link. Blank text is no link; anything else must pass <see cref="IsValidLink"/>.</summary>
    public static bool TryParseLink(string? text, out Uri? link)
    {
        link = null;
        if (string.IsNullOrWhiteSpace(text))
            return true;
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var parsed) || !IsValidLink(parsed))
            return false;
        link = parsed;
        return true;
    }
}

/// <summary>The owner's saved ski resorts, read with <c>user.SavedSkiResorts</c>.</summary>
public interface ISkiResorts
{
    const int MaxResorts = 12;

    /// <summary>Fires after any of the owner's resorts is added, renamed or removed.</summary>
    static ChangeTopic Changed { get; } = new("mountains.resorts");

    /// <summary>Published to the owner after the resort with <paramref name="id"/> is added, renamed or removed. It also fires <see cref="Changed"/>.</summary>
    static ChangeTopic Resort(long id) => Changed with { Alias = id.ToString(CultureInfo.InvariantCulture) };

    /// <summary>Saved resorts in the order they were added.</summary>
    Task<IReadOnlyList<SavedSkiResort>> ListAsync(CancellationToken ct);

    /// <exception cref="ArgumentException"><paramref name="resort"/> isn't valid.</exception>
    Task<(AddSkiResortResult Outcome, long? Id)> AddAsync(NewSkiResort resort, CancellationToken ct);

    /// <summary>Renames the saved resort, returning whether the owner had saved it.</summary>
    /// <exception cref="ArgumentException"><paramref name="name"/> isn't 1 to 80 characters.</exception>
    Task<bool> RenameAsync(long id, string name, CancellationToken ct);

    /// <summary>Removes the saved resort, returning whether the owner had saved it.</summary>
    Task<bool> RemoveAsync(long id, CancellationToken ct);
}

/// <summary>
/// One of the owner's saved resorts, built by the <see cref="ISkiResortFeatureContext"/> chain. Mountain data providers add
/// their features only where they cover the resort. <see cref="Elevation"/> is in metres, and <see cref="Link"/> is the
/// resort's own conditions page, which is never fetched.
/// </summary>
public interface ISkiResort : IFeatureHost
{
    long Id { get; }
    string Name { get; }
    double Latitude { get; }
    double Longitude { get; }
    double? Elevation { get; }
    Uri? Link { get; }
}

/// <summary>
/// The setup a saved resort is built with. Links registered with <c>AddFeatureProvider&lt;ISkiResortFeatureContext, T&gt;</c>
/// change <c>Host.Features</c>.
/// </summary>
public interface ISkiResortFeatureContext : IFeatureContext<ISkiResort>
{
    ITayOsUser User { get; }

    /// <summary>The owner who saved the resort.</summary>
    Guid OwnerId => User.Id;
}

/// <summary>
/// The current user's saved resorts as <see cref="ISkiResort"/> hosts, added by the Mountains module. The first read loads
/// them and adds each to the user's features with <c>AddKeyed(id, resort)</c>. After a change, the next read rebuilds only
/// the resorts that were added or changed and removes the ones that were removed.
/// </summary>
public interface IUserSkiResorts
{
    /// <summary>The saved resorts in the order they were added.</summary>
    Task<IReadOnlyList<ISkiResort>> ListAsync(CancellationToken ct);

    /// <summary>The saved resort with <paramref name="id"/>, or null when the owner hasn't saved it.</summary>
    Task<ISkiResort?> GetAsync(long id, CancellationToken ct);
}

public static class SkiResortUserExtensions
{
    extension(ITayOsUser user)
    {
        /// <summary>The user's saved resorts as feature hosts. Requires the Mountains module.</summary>
        public IUserSkiResorts SkiResorts => user.Features.GetRequiredFeature<IUserSkiResorts>();

        /// <summary>The user's stored resorts, which change them. Requires the Mountains module.</summary>
        public ISkiResorts SavedSkiResorts => user.Features.GetRequiredFeature<ISkiResorts>();
    }
}
