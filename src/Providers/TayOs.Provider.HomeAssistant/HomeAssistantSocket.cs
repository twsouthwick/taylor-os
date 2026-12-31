using System.Text.Json;
using System.Text.Json.Nodes;
using TayOs.Accounts;

namespace TayOs.Provider.HomeAssistant;

/// <summary>
/// A logged-in Home Assistant WebSocket session over the host's credential socket. The host writes the access token into the
/// auth message, so it never passes through the provider. Send only read commands and dispose the session when done.
/// </summary>
internal sealed class HomeAssistantSocket : IAsyncDisposable
{
    // Home Assistant may send other events before a reply; stop reading after a few.
    private const int MaxMessages = 8;

    private readonly ICredentialSocket _socket;
    private int _lastId;

    private HomeAssistantSocket(ICredentialSocket socket) => _socket = socket;

    /// <summary>
    /// Opens the socket and logs in. A rejected token raises <see cref="AccountProviderFailure.ReconnectRequired"/>; any
    /// unexpected message raises <see cref="AccountProviderFailure.Incomplete"/>.
    /// </summary>
    public static async Task<HomeAssistantSocket> ConnectAsync(ICredentialSocketConnector connector, CancellationToken ct)
    {
        var socket = await connector.OpenAsync("api/websocket", ct);
        try
        {
            if (TypeOf(await socket.ReceiveJsonAsync(ct)) != "auth_required")
                throw Incomplete();
            await socket.SendCredentialJsonAsync(JsonSerializer.SerializeToElement(new { type = "auth" }), "access_token", ct);
            return TypeOf(await socket.ReceiveJsonAsync(ct)) switch
            {
                "auth_ok" => new(socket),
                "auth_invalid" => throw new AccountProviderException(AccountProviderFailure.ReconnectRequired),
                _ => throw Incomplete()
            };
        }
        catch
        {
            await socket.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Sends a command, with the properties of <paramref name="arguments"/> after its ID and type, and returns its successful
    /// result. Other messages before the reply are skipped, up to a few.
    /// </summary>
    public async Task<JsonElement> CommandAsync(string type, object? arguments, CancellationToken ct)
    {
        var id = ++_lastId;
        var command = new JsonObject { ["id"] = id, ["type"] = type };
        if (arguments is not null)
            foreach (var (name, value) in JsonSerializer.SerializeToNode(arguments)!.AsObject().ToArray())
                command[name] = value?.DeepClone();
        await _socket.SendJsonAsync(JsonSerializer.SerializeToElement(command), ct);
        for (var messages = 0; messages < MaxMessages; messages++)
        {
            if (await _socket.ReceiveJsonAsync(ct) is not { ValueKind: JsonValueKind.Object } reply)
                throw Incomplete();
            if (!reply.TryGetProperty("id", out var replyId) || replyId.ValueKind != JsonValueKind.Number
                || !replyId.TryGetInt32(out var value) || value != id)
                continue;
            if (TypeOf(reply) != "result"
                || !reply.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True
                || !reply.TryGetProperty("result", out var result))
                throw Incomplete();
            return result;
        }
        throw Incomplete();
    }

    /// <summary>Sends a command with no arguments and returns its successful result.</summary>
    public Task<JsonElement> CommandAsync(string type, CancellationToken ct) => CommandAsync(type, null, ct);

    public ValueTask DisposeAsync() => _socket.DisposeAsync();

    private static string? TypeOf(JsonElement? message) =>
        message is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty("type", out var type)
            && type.ValueKind == JsonValueKind.String ? type.GetString() : null;

    private static AccountProviderException Incomplete() => new(AccountProviderFailure.Incomplete);
}
