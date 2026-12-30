using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Home;
using TayOs.Services;
using TayOs.Tasks;

namespace TayOs.Provider.HomeAssistant;

internal sealed class HomeAssistantAccountProvider : ICredentialAccountProvider
{
    internal static readonly AccountProviderKind ProviderKind = new("homeassistant", "Home Assistant")
    {
        AccountTypeHint = "Connect to your Home Assistant server with a long-lived access token."
    };

    internal static readonly AccountCredentialField[] Fields =
    [
        new("server", "Server address", AccountCredentialFieldKind.Address)
        {
            Help = "Enter the base URL, including the port if needed. Use HTTPS or a private address allowed by your Taylor OS operator."
        },
        new("token", "Long-lived access token", AccountCredentialFieldKind.Secret)
        {
            Help = "Use a dedicated non-admin Home Assistant user and create a token under Profile > Security."
        }
    ];

    private static readonly ConnectedAccountAccess SupportedAccess =
        CalendarAccountAccess.Read | TasksAccountAccess.Read | HomeAccountAccess.Read;

    public AccountProviderKind Kind => ProviderKind;

    public ServerAccountCredential? Validate(IReadOnlyDictionary<string, string> fields)
    {
        if (!fields.TryGetValue("server", out var server) || !fields.TryGetValue("token", out var token)
            || server.Any(char.IsControl)
            || !Uri.TryCreate(server.Trim(), UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https")
            || address.Host.Length == 0 || address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0
            || token.Length is 0 or > 4096
            || !token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '+' or '/' or '='))
            return null;

        var baseAddress = new UriBuilder(address) { Path = address.AbsolutePath.TrimEnd('/') + "/" }.Uri;
        return new(baseAddress, $"Bearer {token}");
    }

    public async Task<CredentialVerification?> CheckAsync(HttpClient client, ConnectedAccountAccess access, CancellationToken ct)
    {
        try
        {
            return await VerifyAsync(client, access, ct) is { } profile ? new CredentialVerification.Accepted(profile) : null;
        }
        catch (AccountProviderException ex) when (ex.Failure is AccountProviderFailure.ReconnectRequired or AccountProviderFailure.Transient)
        {
            return new CredentialVerification.Refused(ex.Failure == AccountProviderFailure.ReconnectRequired
                ? "Home Assistant rejected the access token. Enter a valid token and try again."
                : "Home Assistant is temporarily unavailable. Try again when the server is reachable.");
        }
    }

    public async Task<ProviderAccount?> VerifyAsync(HttpClient client, ConnectedAccountAccess access, CancellationToken ct)
    {
        if (access.IsEmpty || !SupportedAccess.Contains(access) || client.BaseAddress is not { } address)
            return null;

        try
        {
            if (await ReadFieldAsync(client, "api/", "message", ct) != "API running."
                || string.IsNullOrWhiteSpace(await ReadFieldAsync(client, "api/config", "version", ct)))
                return null;
        }
        catch (JsonException)
        {
            return null;
        }

        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(address.AbsoluteUri)));
        return new(id, Kind.Label);
    }

    private static async Task<string?> ReadFieldAsync(HttpClient client, string path, string field, CancellationToken ct)
    {
        using var response = await client.GetAsync(path, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        if ((int)response.StatusCode >= 500)
            throw new AccountProviderException(AccountProviderFailure.Transient);
        if (!response.IsSuccessStatusCode)
            return null;

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty(field, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
