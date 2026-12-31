using System.Text.Json;

namespace TayOs.Accounts;

/// <summary>
/// Opens a WebSocket to a credential account's own server through the host. The host binds it on credential accounts
/// before provider links run and removes it after they return, so a provider link captures it while binding its features.
/// The host applies the account's network policy, deadline and message cap, and never exposes the stored credential.
/// </summary>
public interface ICredentialSocketConnector
{
    /// <summary>
    /// Opens a socket to <paramref name="relativePath"/> under the account's server address, using <c>ws</c> or <c>wss</c>
    /// for <c>http</c> or <c>https</c>. The upgrade request carries no credential. Failures are
    /// <see cref="AccountProviderException"/>s or a <see cref="Services.DestinationBlockedException"/>, as for account HTTP.
    /// </summary>
    Task<ICredentialSocket> OpenAsync(string relativePath, CancellationToken ct);
}

/// <summary>One host-owned WebSocket. Send and receive JSON text messages only; dispose it when done.</summary>
public interface ICredentialSocket : IAsyncDisposable
{
    /// <summary>Sends <paramref name="message"/> as one text message.</summary>
    Task SendJsonAsync(JsonElement message, CancellationToken ct);

    /// <summary>
    /// Sends the JSON object <paramref name="message"/> with the host writing the stored credential as the string property
    /// <paramref name="credentialProperty"/>. The object must not already contain that property.
    /// </summary>
    Task SendCredentialJsonAsync(JsonElement message, string credentialProperty, CancellationToken ct);

    /// <summary>Receives one complete JSON text message, or null when the server closes the socket.</summary>
    Task<JsonElement?> ReceiveJsonAsync(CancellationToken ct);
}
