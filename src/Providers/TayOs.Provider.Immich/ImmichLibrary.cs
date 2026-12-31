using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using TayOs.Accounts;
using TayOs.Photos;

namespace TayOs.Provider.Immich;

/// <summary>Links into the Immich web app. Only https servers get links; they never contact the server.</summary>
internal static class ImmichLinks
{
    public static Uri? Photo(HttpClient client, string photoKey) => Link(client, "photos", photoKey);

    public static Uri? Album(HttpClient client, string albumId) => Link(client, "albums", albumId);

    private static Uri? Link(HttpClient client, string section, string id) =>
        client.BaseAddress is { Scheme: "https" } server && Guid.TryParseExact(id, "D", out var key)
            ? new Uri(server, $"{section}/{key:D}")
            : null;
}

/// <summary>
/// Reads Immich albums and photos through the account's pinned client. Only each album's ID, name, photo count and cover,
/// and each asset's ID, type, capture date (localDateTime, else fileCreatedAt), trashed flag, visibility and thumbhash are
/// read. Search requests ask Immich to leave out
/// EXIF and people, and locked, hidden and trashed assets are skipped.
/// </summary>
internal sealed class ImmichPhotoLibrary(HttpClient client) : IPhotoLibraryFeature
{
    private static readonly string[] LibraryVisibilities = ["timeline", "archive"];
    private static readonly string[] HiddenVisibilities = ["locked", "hidden"];

    public async Task<IReadOnlyList<PhotoAlbum>> ListAlbumsAsync(CancellationToken ct)
    {
        using var response = await client.GetAsync("api/albums", HttpCompletionOption.ResponseHeadersRead, ct);
        using var document = await ReadAsync(response, ct);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new JsonException("Immich returned albums in an unexpected shape.");

        var albums = new List<PhotoAlbum>();
        foreach (var album in document.RootElement.EnumerateArray())
        {
            if (album.ValueKind != JsonValueKind.Object || Id(album, "id") is not { } id
                || String(album, "albumName") is not { } name)
                continue;
            var count = album.TryGetProperty("assetCount", out var value) && value.TryGetInt32(out var number) && number >= 0 ? number : 0;
            albums.Add(new(id, name, count, Id(album, "albumThumbnailAssetId")));
        }
        return albums;
    }

    public async Task<PhotoPage> ReadPageAsync(PhotoCollection collection, string? cursor, int size, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        var filter = new JsonObject();
        if (collection.AlbumId is { } albumId)
        {
            // Immich album IDs are UUIDs; anything else can't name an album and never reaches the server.
            if (!Guid.TryParseExact(albumId, "D", out var album))
                throw new AccountProviderException(AccountProviderFailure.NotFound);
            filter["albumIds"] = new JsonObject { ["any"] = new JsonArray(album.ToString("D")) };
            filter["visibility"] = new JsonObject { ["notIn"] = new JsonArray([.. HiddenVisibilities.Select(v => JsonValue.Create(v))]) };
        }
        else
        {
            filter["visibility"] = new JsonObject { ["in"] = new JsonArray([.. LibraryVisibilities.Select(v => JsonValue.Create(v))]) };
        }

        var body = new JsonObject
        {
            ["size"] = size,
            ["orderBy"] = new JsonObject { ["field"] = "fileCreatedAt", ["direction"] = "desc" },
            ["withExif"] = false,
            ["withPeople"] = false,
            ["filter"] = filter
        };
        if (cursor is not null)
            body["cursor"] = cursor;

        using var response = await client.PostAsJsonAsync("api/search/metadata", body, ct);
        using var document = await ReadAsync(response, ct);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Object
            || !assets.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new JsonException("Immich returned search results in an unexpected shape.");

        var photos = new List<PhotoItem>();
        foreach (var asset in items.EnumerateArray())
        {
            if (photos.Count == size)
                break;
            if (ReadItem(asset) is { } item)
                photos.Add(item);
        }
        return new(photos, String(assets, "nextCursor"));
    }

    public Uri? WebLink(string photoKey) => ImmichLinks.Photo(client, photoKey);

    public Uri? AlbumLink(string albumId) => ImmichLinks.Album(client, albumId);

    private static PhotoItem? ReadItem(JsonElement asset)
    {
        if (asset.ValueKind != JsonValueKind.Object || asset.TryGetProperty("isTrashed", out var trashed) && trashed.ValueKind == JsonValueKind.True
            || String(asset, "visibility") is not { } visibility || HiddenVisibilities.Contains(visibility)
            || Id(asset, "id") is not { } id)
            return null;
        var kind = String(asset, "type") switch
        {
            "IMAGE" => PhotoKind.Photo,
            "VIDEO" => PhotoKind.Video,
            _ => (PhotoKind?)null
        };
        if (kind is null)
            return null;
        // localDateTime is the capture time on the photographer's clock, written as if it were UTC; its date is the one
        // to show. fileCreatedAt is the UTC capture time, used only when localDateTime is missing.
        var takenOn = LocalDate(String(asset, "localDateTime"))
            ?? (String(asset, "fileCreatedAt") is { } created
                && DateTimeOffset.TryParse(created, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                    ? DateOnly.FromDateTime(at.UtcDateTime)
                    : (DateOnly?)null);
        var placeholder = String(asset, "thumbhash") is { } hash && PhotoMemoryLimits.IsPlaceholder(hash) ? hash : null;
        return new(id, kind.Value, takenOn, placeholder);
    }

    private static DateOnly? LocalDate(string? value) =>
        value is { Length: >= 10 } && DateOnly.TryParseExact(value.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date)
            ? date
            : null;

    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
            case HttpStatusCode.TooManyRequests:
                throw new AccountProviderException(AccountProviderFailure.Throttled);
            case HttpStatusCode.BadRequest or HttpStatusCode.NotFound:
                throw new AccountProviderException(AccountProviderFailure.NotFound);
        }
        if (!response.IsSuccessStatusCode)
            throw new AccountProviderException(AccountProviderFailure.Transient);

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    private static string? Id(JsonElement value, string name) =>
        String(value, name) is { } id && Guid.TryParseExact(id, "D", out var key) ? key.ToString("D") : null;

    private static string? String(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
}
