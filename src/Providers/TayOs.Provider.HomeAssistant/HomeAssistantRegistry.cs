using System.Text.Json;
using TayOs.Accounts;
using static TayOs.Provider.HomeAssistant.HomeAssistantApi;

namespace TayOs.Provider.HomeAssistant;

/// <summary>
/// Lists a domain's entities from Home Assistant's entity registry over one host-owned WebSocket. It sends the login and
/// one <c>config/entity_registry/list_for_display</c> command filtered to the domain, which returns registry entries
/// without states, so the provider never reads every entity's state. Entries that aren't well-formed IDs in the domain are
/// dropped but count toward <paramref name="maxEntities"/>; more than that fails the read.
/// </summary>
internal static class HomeAssistantRegistry
{
    private const int CommandId = 1;
    // Home Assistant may send other events before the reply; stop reading after a few.
    private const int MaxMessages = 8;

    internal static async Task<IReadOnlyList<string>> ListEntitiesAsync(ICredentialSocketConnector connector, string domain,
        int maxEntities, CancellationToken ct)
    {
        await using var socket = await connector.OpenAsync("api/websocket", ct);
        if (Type(await ReceiveAsync(socket, ct)) != "auth_required")
            throw Incomplete();
        await socket.SendCredentialJsonAsync(JsonSerializer.SerializeToElement(new { type = "auth" }), "access_token", ct);
        switch (Type(await ReceiveAsync(socket, ct)))
        {
            case "auth_ok":
                break;
            case "auth_invalid":
                throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
            default:
                throw Incomplete();
        }

        await socket.SendJsonAsync(JsonSerializer.SerializeToElement(new
        {
            id = CommandId,
            type = "config/entity_registry/list_for_display",
            include = new { domains = new[] { domain } }
        }), ct);
        for (var messages = 0; messages < MaxMessages; messages++)
        {
            var message = await ReceiveAsync(socket, ct);
            if (message.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var value)
                && value == CommandId)
                return Entities(message, domain, maxEntities);
        }
        throw Incomplete();
    }

    private static IReadOnlyList<string> Entities(JsonElement message, string domain, int maxEntities)
    {
        if (Type(message) != "result" || !message.TryGetProperty("success", out var success)
            || success.ValueKind != JsonValueKind.True || !message.TryGetProperty("result", out var result)
            || result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("entities", out var entries)
            || entries.ValueKind != JsonValueKind.Array)
            throw Incomplete();
        if (entries.GetArrayLength() > maxEntities)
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

    private static async Task<JsonElement> ReceiveAsync(ICredentialSocket socket, CancellationToken ct) =>
        await socket.ReceiveJsonAsync(ct) is { ValueKind: JsonValueKind.Object } message ? message : throw Incomplete();

    private static string? Type(JsonElement message) =>
        message.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String ? type.GetString() : null;
}
