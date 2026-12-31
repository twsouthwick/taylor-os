using System.Text.Json;
using TayOs.Accounts;
using TayOs.Home;

namespace TayOs.Provider.HomeAssistant;

/// <summary>
/// Resolves the areas of allowlisted entities from the entity, device and area registries in one short socket session.
/// It sends only those three list commands. Other entities and areas are skipped while reading, device rows are held only
/// to resolve parent areas, and only area names for the listed entities are returned.
/// </summary>
internal sealed class HomeAssistantAreas(ICredentialSocketConnector connector) : IHomeAreaReader
{
    internal const int MaxEntities = 10_000;
    internal const int MaxDevices = 5_000;
    internal const int MaxAreas = 1_000;

    public async Task<IReadOnlyDictionary<string, string>> ReadAreasAsync(IReadOnlyCollection<string> entityIds, CancellationToken ct)
    {
        var wanted = entityIds.ToHashSet(StringComparer.Ordinal);
        if (wanted.Count == 0)
            return new Dictionary<string, string>();

        await using var socket = await HomeAssistantSocket.ConnectAsync(connector, ct);

        // An entity's own area ("ai") overrides its device's ("di"). The display list omits "ai" when it isn't overridden.
        var entities = new Dictionary<string, (string? Device, string? Area)>(StringComparer.Ordinal);
        var listed = await socket.CommandAsync("config/entity_registry/list_for_display", ct);
        if (listed.ValueKind != JsonValueKind.Object || !listed.TryGetProperty("entities", out var entityRows))
            throw Incomplete();
        foreach (var row in Rows(entityRows, MaxEntities))
            if (Text(row, "ei") is { } id && wanted.Contains(id))
                entities[id] = (Text(row, "di"), Text(row, "ai"));

        var devices = entities.Values.Where(entity => entity.Area is null).Select(entity => entity.Device).OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        // A child device ("parent_device_id") without its own area inherits its parent's, one level only: a parent is a
        // regular device. A hub link ("via_device_id") is never followed, matching Home Assistant. Parents can come later in
        // the list, so each device's area and parent are held only until the list is read.
        var registry = new Dictionary<string, (string? Area, string? Parent)>(StringComparer.Ordinal);
        foreach (var row in Rows(await socket.CommandAsync("config/device_registry/list", ct), MaxDevices))
            if (Text(row, "id") is { } id)
                registry[id] = (Text(row, "area_id"), Text(row, "parent_device_id"));
        var deviceAreas = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in devices)
            if (registry.GetValueOrDefault(id) is var (area, parent)
                && (area ?? (parent is null ? null : registry.GetValueOrDefault(parent).Area)) is { } resolvedArea)
                deviceAreas[id] = resolvedArea;
        registry.Clear();

        var resolved = entities.Select(entity => (Entity: entity.Key,
                Area: entity.Value.Area ?? (entity.Value.Device is { } device ? deviceAreas.GetValueOrDefault(device) : null)))
            .Where(entity => entity.Area is not null).ToArray();
        var areaIds = resolved.Select(entity => entity.Area!).ToHashSet(StringComparer.Ordinal);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in Rows(await socket.CommandAsync("config/area_registry/list", ct), MaxAreas))
            if (Text(row, "area_id") is { } id && areaIds.Contains(id) && Text(row, "name") is { } name)
                names[id] = name;

        return resolved.Where(entity => names.ContainsKey(entity.Area!))
            .ToDictionary(entity => entity.Entity, entity => names[entity.Area!], StringComparer.Ordinal);
    }

    private static IEnumerable<JsonElement> Rows(JsonElement list, int max)
    {
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > max)
            throw Incomplete();
        return list.EnumerateArray().Where(row => row.ValueKind == JsonValueKind.Object);
    }

    private static string? Text(JsonElement row, string property) =>
        row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : null;

    private static AccountProviderException Incomplete() => new(AccountProviderFailure.Incomplete);
}
