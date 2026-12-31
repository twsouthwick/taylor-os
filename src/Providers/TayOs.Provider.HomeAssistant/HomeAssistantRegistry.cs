using System.Text.Json;
using TayOs.Accounts;
using static TayOs.Provider.HomeAssistant.HomeAssistantApi;

namespace TayOs.Provider.HomeAssistant;

/// <summary>
/// Lists a domain's entities from Home Assistant's entity registry over one <see cref="HomeAssistantSocket"/> session. It
/// sends the login and one <c>config/entity_registry/list_for_display</c> command filtered to the domain, which returns
/// registry entries without states, so the provider never reads every entity's state. Entries that aren't well-formed IDs in the domain are
/// dropped but count toward <paramref name="maxEntities"/>; more than that fails the read.
/// </summary>
internal static class HomeAssistantRegistry
{
    internal static async Task<IReadOnlyList<string>> ListEntitiesAsync(ICredentialSocketConnector connector, string domain,
        int maxEntities, CancellationToken ct)
    {
        await using var socket = await HomeAssistantSocket.ConnectAsync(connector, ct);
        var result = await socket.CommandAsync("config/entity_registry/list_for_display",
            new { include = new { domains = new[] { domain } } }, ct);
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("entities", out var entries)
            || entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() > maxEntities)
            throw Incomplete();

        var entities = new List<string>();
        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Object && Raw(entry, "ei") is { } entity && IsEntity(entity, domain)
                && !entities.Contains(entity, StringComparer.Ordinal))
                entities.Add(entity);
        }
        return entities;
    }
}
