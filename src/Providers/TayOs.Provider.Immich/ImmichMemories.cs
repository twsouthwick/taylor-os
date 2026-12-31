using System.Globalization;
using System.Net;
using System.Text.Json;
using TayOs.Accounts;
using TayOs.Photos;

namespace TayOs.Provider.Immich;

/// <summary>
/// Reads Immich "On this day" memories through the account's pinned client. Only each memory's type, year and trashed flag
/// and each asset's ID, trashed flag, visibility and thumbhash are read; people, places and other metadata are never touched.
/// Birthday memories are skipped because they name a person.
/// </summary>
internal sealed class ImmichPhotoMemories(HttpClient client) : IPhotoMemoriesFeature
{
    // Locked and hidden assets never leave Immich's own views.
    private static readonly string[] ShownVisibilities = ["timeline", "archive"];

    public async Task<IReadOnlyList<PhotoMemory>> ReadOnThisDayAsync(DateOnly date, CancellationToken ct)
    {
        var query = $"api/memories?for={date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}&type=on_this_day&isTrashed=false";
        using var response = await client.GetAsync(query, HttpCompletionOption.ResponseHeadersRead, ct);
        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
            case HttpStatusCode.TooManyRequests:
                throw new AccountProviderException(AccountProviderFailure.Throttled);
            case >= HttpStatusCode.InternalServerError:
                throw new AccountProviderException(AccountProviderFailure.Transient);
        }
        if (!response.IsSuccessStatusCode)
            throw new AccountProviderException(AccountProviderFailure.Transient);

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return Read(document.RootElement);
    }

    public Uri? WebLink(string photoKey) =>
        client.BaseAddress is { Scheme: "https" } server && Guid.TryParseExact(photoKey, "D", out var asset)
            ? new Uri(server, $"photos/{asset:D}")
            : null;

    private static PhotoMemory[] Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array)
            throw new JsonException("Immich returned memories in an unexpected shape.");

        var years = new SortedDictionary<int, List<MemoryPhoto>>(Comparer<int>.Create((a, b) => b.CompareTo(a)));
        foreach (var memory in root.EnumerateArray())
        {
            if (memory.ValueKind != JsonValueKind.Object || String(memory, "type") != "on_this_day" || Bool(memory, "isTrashed")
                || !memory.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("year", out var yearValue) || !yearValue.TryGetInt32(out var year)
                || year is < PhotoMemoryLimits.MinYear or > PhotoMemoryLimits.MaxYear
                || !memory.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                continue;

            if (!years.TryGetValue(year, out var photos))
                years[year] = photos = [];
            foreach (var asset in assets.EnumerateArray())
            {
                if (photos.Count == PhotoMemoryLimits.MaxPhotosPerYear)
                    break;
                // At most a few photos are kept per year, so checking them for duplicates stays cheap.
                if (ReadPhoto(asset) is { } photo && photos.All(saved => saved.Key != photo.Key))
                    photos.Add(photo);
            }
        }

        return [.. years.Where(year => year.Value.Count > 0).Take(PhotoMemoryLimits.MaxYears)
            .Select(year => new PhotoMemory(year.Key, year.Value))];
    }

    private static MemoryPhoto? ReadPhoto(JsonElement asset)
    {
        if (asset.ValueKind != JsonValueKind.Object || Bool(asset, "isTrashed")
            || String(asset, "visibility") is not { } visibility || !ShownVisibilities.Contains(visibility)
            || String(asset, "id") is not { } id || !Guid.TryParseExact(id, "D", out var key))
            return null;
        var placeholder = String(asset, "thumbhash") is { } hash && PhotoMemoryLimits.IsPlaceholder(hash) ? hash : null;
        return new(key.ToString("D"), placeholder);
    }

    private static string? String(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;

    private static bool Bool(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.True;
}
