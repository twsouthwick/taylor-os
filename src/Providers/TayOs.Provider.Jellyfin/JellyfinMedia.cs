using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TayOs.Accounts;
using TayOs.Images;
using TayOs.Media;

namespace TayOs.Provider.Jellyfin;

/// <summary>
/// Reads the signed-in user's resume list, libraries and latest titles through the account's pinned client. It never
/// requests playback or stream endpoints.
/// </summary>
internal sealed class JellyfinMediaReader(HttpClient client, Guid server, Guid user) : IMediaLibraryReader
{
    /// <summary>Reads the server and user IDs from the saved <c>{server:N}:{user:N}</c> account ID.</summary>
    public static JellyfinMediaReader? For(HttpClient client, string providerAccountId) =>
        providerAccountId.Split(':') is [var serverText, var userText]
            && Guid.TryParseExact(serverText, "N", out var server) && server != Guid.Empty
            && Guid.TryParseExact(userText, "N", out var user) && user != Guid.Empty
            ? new(client, server, user) : null;

    private const string ItemFields = "Fields=DateCreated,DateLastMediaAdded&EnableUserData=true&EnableImageTypes=Primary&ImageTypeLimit=1";

    // Libraries that hold video. Music, books, photos, playlists and live TV aren't shown.
    private static readonly HashSet<string> VideoCollections = new(StringComparer.OrdinalIgnoreCase)
    {
        "movies", "tvshows", "homevideos", "musicvideos", "mixed"
    };

    public async Task<IReadOnlyList<MediaItem>> ReadContinueWatchingAsync(int limit, CancellationToken ct)
    {
        var result = await GetAsync<ItemsResult>(
            $"UserItems/Resume?userId={user:N}&Limit={Limit(limit)}&MediaTypes=Video&{ItemFields}", ct);
        return Map(result.Items, limit);
    }

    public async Task<IReadOnlyList<MediaLibrary>> ReadLibrariesAsync(CancellationToken ct)
    {
        var result = await GetAsync<ItemsResult>($"UserViews?userId={user:N}", ct);
        return [.. (result.Items ?? [])
            .Where(view => view.CollectionType is null || VideoCollections.Contains(view.CollectionType))
            .Select(view => Guid.TryParse(view.Id, out var id) && id != Guid.Empty
                ? new MediaLibrary(id.ToString("N"), view.Name ?? "Library") : null)
            .OfType<MediaLibrary>()];
    }

    public async Task<IReadOnlyList<MediaItem>> ReadRecentlyAddedAsync(string libraryId, int limit, CancellationToken ct)
    {
        if (!Guid.TryParseExact(libraryId, "N", out var library))
            return [];
        var items = await GetAsync<List<ItemDto>>(
            $"Items/Latest?userId={user:N}&ParentId={library:N}&Limit={Limit(limit)}&GroupItems=true&{ItemFields}", ct);
        return Map(items, limit);
    }

    private static int Limit(int limit) => Math.Clamp(limit, 1, 50);

    private IReadOnlyList<MediaItem> Map(IReadOnlyList<ItemDto>? items, int limit) =>
        [.. (items ?? []).Select(Map).OfType<MediaItem>().Take(limit)];

    private MediaItem? Map(ItemDto item)
    {
        if (!Guid.TryParse(item.Id, out var id) || id == Guid.Empty
            || client.BaseAddress is not { } address)
            return null;

        var kind = item.Type switch
        {
            "Movie" => MediaItemKind.Movie,
            "Episode" => MediaItemKind.Episode,
            "Series" => MediaItemKind.Series,
            "Video" or "MusicVideo" => MediaItemKind.Video,
            _ => MediaItemKind.Other
        };
        var title = item.Name is { Length: > 0 } name ? name : "Untitled";
        var subtitle = kind == MediaItemKind.Episode ? EpisodeLine(item) : item.ProductionYear?.ToString(CultureInfo.InvariantCulture);

        // An episode shows its series poster when the series has one.
        var posterId = kind == MediaItemKind.Episode && item.SeriesPrimaryImageTag is { Length: > 0 }
            && Guid.TryParse(item.SeriesId, out var series) && series != Guid.Empty ? series
            : item.ImageTags?.ContainsKey("Primary") == true ? id : (Guid?)null;

        return new(id.ToString("N"), title, kind, new Uri(address, $"web/#/details?id={id:N}&serverId={server:N}"))
        {
            Subtitle = subtitle,
            Progress = item.UserData?.PlayedPercentage is { } percent and > 0 ? percent / 100 : null,
            Poster = posterId is { } poster ? new ImageRef(poster.ToString("N")) : null,
            SeriesName = kind == MediaItemKind.Episode ? item.SeriesName : null,
            SeasonNumber = kind == MediaItemKind.Episode ? item.ParentIndexNumber : null,
            EpisodeNumber = kind == MediaItemKind.Episode ? item.IndexNumber : null,
            // A grouped series or season keeps its own creation date; its newest episode's date is what was added.
            AddedAt = item.DateLastMediaAdded is { } latest && (item.DateCreated is not { } created || latest > created)
                ? latest : item.DateCreated
        };
    }

    private static string? EpisodeLine(ItemDto item)
    {
        var number = (item.ParentIndexNumber, item.IndexNumber) switch
        {
            ({ } season, { } episode) => $"S{season} · E{episode}",
            (null, { } episode) => $"E{episode}",
            _ => null
        };
        return (item.SeriesName, number) switch
        {
            ({ Length: > 0 } series, { } n) => $"{series} · {n}",
            ({ Length: > 0 } series, null) => series,
            (_, var n) => n
        };
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken ct)
    {
        using var response = await client.GetAsync(path, ct);
        JellyfinResponses.ThrowOnFailure(response);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new AccountProviderException(AccountProviderFailure.NotFound);
        // A failed or unreadable list must not look like an empty one.
        if (!response.IsSuccessStatusCode)
            throw new AccountProviderException(AccountProviderFailure.Incomplete);
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(ct)
                ?? throw new AccountProviderException(AccountProviderFailure.Incomplete);
        }
        catch (JsonException)
        {
            throw new AccountProviderException(AccountProviderFailure.Incomplete);
        }
    }

    private sealed record ItemsResult(List<ItemDto>? Items);

    private sealed record ItemDto(string? Id, string? Name, string? Type, string? CollectionType,
        string? SeriesName, string? SeriesId, string? SeriesPrimaryImageTag, int? ParentIndexNumber, int? IndexNumber,
        int? ProductionYear, DateTimeOffset? DateCreated, DateTimeOffset? DateLastMediaAdded, Dictionary<string, string>? ImageTags, UserItemData? UserData);

    private sealed record UserItemData(double? PlayedPercentage);
}

/// <summary>Opens a title's primary image as a server-sized poster. Only GUID keys reach the server.</summary>
internal sealed class JellyfinImageFeature(HttpClient client) : IAccountImageFeature
{
    public async Task<AccountImageContent?> OpenAsync(ImageRef image, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (!Guid.TryParseExact(image.Key, "N", out var item) || item == Guid.Empty)
            return null;

        var height = image.Variant == ImageVariant.Preview ? 720 : 300;
        var response = await client.GetAsync($"Items/{item:N}/Images/Primary?fillHeight={height}&quality=90",
            HttpCompletionOption.ResponseHeadersRead, ct);
        try
        {
            JellyfinResponses.ThrowOnFailure(response);
            if (!response.IsSuccessStatusCode)
            {
                response.Dispose();
                return null;
            }

            var stream = await response.Content.ReadAsStreamAsync(ct);
            return new(stream, response.Content.Headers.ContentType?.MediaType)
            {
                DeclaredLength = response.Content.Headers.ContentLength
            };
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}

internal static class JellyfinResponses
{
    public static void ThrowOnFailure(HttpResponseMessage response)
    {
        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
            case HttpStatusCode.TooManyRequests:
                throw new AccountProviderException(AccountProviderFailure.Throttled);
            case >= HttpStatusCode.InternalServerError:
                throw new AccountProviderException(AccountProviderFailure.Transient);
        }
    }
}
