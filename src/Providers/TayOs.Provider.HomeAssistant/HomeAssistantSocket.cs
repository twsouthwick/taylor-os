using System.Text.Json;
using TayOs.Accounts;

namespace TayOs.Provider.HomeAssistant;

/// <summary>
/// A logged-in Home Assistant WebSocket session over the host's credential socket. The host writes the access token into the
/// auth message, so it never passes through the provider. Send only read commands and dispose the session when done.
/// </summary>
internal sealed class HomeAssistantSocket : IAsyncDisposable
{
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

    /// <summary>Sends a command with no arguments and returns its successful result.</summary>
    public async Task<JsonElement> CommandAsync(string type, CancellationToken ct)
    {
        var id = ++_lastId;
        await _socket.SendJsonAsync(JsonSerializer.SerializeToElement(new { id, type }), ct);
        if (await _socket.ReceiveJsonAsync(ct) is not { ValueKind: JsonValueKind.Object } reply
            || !reply.TryGetProperty("id", out var replyId) || replyId.ValueKind != JsonValueKind.Number
            || !replyId.TryGetInt32(out var value) || value != id
            || TypeOf(reply) != "result"
            || !reply.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True
            || !reply.TryGetProperty("result", out var result))
            throw Incomplete();
        return result;
    }

    public ValueTask DisposeAsync() => _socket.DisposeAsync();

    private static string? TypeOf(JsonElement? message) =>
        message is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty("type", out var type)
            && type.ValueKind == JsonValueKind.String ? type.GetString() : null;

    private static AccountProviderException Incomplete() => new(AccountProviderFailure.Incomplete);
}
