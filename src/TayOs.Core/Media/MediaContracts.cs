using TayOs.Images;
using TayOs.Services;

namespace TayOs.Media;

public enum MediaItemKind { Movie, Episode, Series, Video, Other }

/// <summary>
/// One title on a media server as its provider describes it. Text is untrusted provider data. <see cref="OpenUrl"/> opens
/// the title on the owner's own server; it never plays or streams anything through Taylor OS.
/// </summary>
public sealed record MediaItem(string Id, string Title, MediaItemKind Kind, Uri OpenUrl)
{
    /// <summary>A secondary line, such as an episode's series and number.</summary>
    public string? Subtitle { get; init; }

    /// <summary>How much has been watched, from 0 to 1, or null when the title hasn't been started.</summary>
    public double? Progress { get; init; }

    /// <summary>The poster, resolved only through the owner's account image links.</summary>
    public ImageRef? Poster { get; init; }

    /// <summary>For an episode, its series' name. Untrusted provider text.</summary>
    public string? SeriesName { get; init; }

    public int? SeasonNumber { get; init; }
    public int? EpisodeNumber { get; init; }

    /// <summary>When the title was added to the server.</summary>
    public DateTimeOffset? AddedAt { get; init; }
}

/// <summary>One of the owner's video libraries on a media server.</summary>
public sealed record MediaLibrary(string Id, string Name);

/// <summary>
/// Reads what the account's user is watching and what's new. A provider binds it on accounts with Media read access. It
/// only reads; there is no playback control.
/// </summary>
public interface IMediaLibraryReader
{
    /// <exception cref="Accounts.AccountProviderException">The provider failed or rejected the credential.</exception>
    Task<IReadOnlyList<MediaItem>> ReadContinueWatchingAsync(int limit, CancellationToken ct);

    /// <exception cref="Accounts.AccountProviderException">The provider failed or rejected the credential.</exception>
    Task<IReadOnlyList<MediaLibrary>> ReadLibrariesAsync(CancellationToken ct);

    /// <exception cref="Accounts.AccountProviderException">The provider failed or rejected the credential.</exception>
    Task<IReadOnlyList<MediaItem>> ReadRecentlyAddedAsync(string libraryId, int limit, CancellationToken ct);
}

public enum MediaSourceStatus { Fresh, Unavailable, Reconnect }

public sealed record MediaLibraryItems(MediaLibrary Library, MediaSourceStatus Status, IReadOnlyList<MediaItem> Items);

/// <summary>One account's continue-watching list and, when read, its libraries' recently added titles.</summary>
public sealed record MediaAccountItems(string Alias, string DisplayName, MediaSourceStatus Status,
    IReadOnlyList<MediaItem> ContinueWatching, IReadOnlyList<MediaLibraryItems> Libraries);

public static class MediaLimits
{
    public const int ContinueWatching = 12;
    public const int RecentlyAdded = 12;
    public const int MaxLibraries = 12;
    public const int TodayItems = 4;
    public const int MaxTextLength = 200;
    public const int MaxIdLength = 64;

    /// <summary>How long one read of every account may take. Whatever hasn't answered by then shows as unavailable.</summary>
    public static readonly TimeSpan ReadDeadline = TimeSpan.FromSeconds(10);
}

/// <summary>
/// The user's media across every account with Media read access, which the Media module adds. Read it with
/// <c>user.Media</c>. Reads go to the provider every time; nothing is saved.
/// </summary>
public interface IUserMedia
{
    /// <summary>Each account's continue-watching list. Libraries aren't read.</summary>
    Task<IReadOnlyList<MediaAccountItems>> ReadContinueWatchingAsync(CancellationToken ct);

    /// <summary>Each account's continue-watching list and every library's recently added titles.</summary>
    Task<IReadOnlyList<MediaAccountItems>> ReadOverviewAsync(CancellationToken ct);
}

public static class UserMediaExtensions
{
    extension(ITayOsUser user)
    {
        public IUserMedia Media => user.Features.Get<IUserMedia>()
            ?? throw new InvalidOperationException("The user's media wasn't added by the Media module.");
    }
}
