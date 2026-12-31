using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TayOs.Accounts;
using TayOs.Photos;
using TayOs.Services;

namespace TayOs.Provider.Immich;

internal sealed class ImmichAccountProvider : ICredentialAccountProvider
{
    internal const int SupportedMajorVersion = 4;

    internal static readonly AccountProviderKind ProviderKind = new("immich", "Immich")
    {
        AccountTypeHint = "Connect to your Immich server with a read-only API key."
    };

    // Exactly what the Photos features read: the user, memories, albums, asset metadata and thumbnails.
    internal static readonly string[] RequiredPermissions = ["user.read", "memory.read", "album.read", "asset.read", "asset.view"];

    internal static readonly AccountCredentialField[] Fields =
    [
        new("server", "Server address", AccountCredentialFieldKind.Address)
        {
            Help = "Enter the base URL of your Immich server, including the port if needed. "
                + "Use HTTPS or a private address allowed by your Taylor OS operator."
        },
        new("key", "API key", AccountCredentialFieldKind.Secret)
        {
            Help = "In Immich, open Account Settings > API Keys and create a key with only these permissions: "
                + string.Join(", ", RequiredPermissions) + "."
        }
    ];

    private const int MaxListedPermissions = 8;

    public AccountProviderKind Kind => ProviderKind;

    // Immich reads API keys only from this header; a Bearer Authorization value is treated as a login session.
    public string? CredentialHeader => "x-api-key";

    public ServerAccountCredential? Validate(IReadOnlyDictionary<string, string> fields)
    {
        if (!fields.TryGetValue("server", out var server) || !fields.TryGetValue("key", out var key)
            || server.Any(char.IsControl)
            || !Uri.TryCreate(server.Trim(), UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https")
            || address.Host.Length == 0 || address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0
            || key.Length is 0 or > 512 || !key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return null;

        var path = address.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/api", StringComparison.OrdinalIgnoreCase))
            path = path[..^"/api".Length];
        return new(new UriBuilder(address) { Path = path + "/" }.Uri, key);
    }

    public async Task<CredentialVerification?> CheckAsync(HttpClient client, ConnectedAccountAccess access, CancellationToken ct)
    {
        if (access.IsEmpty || !PhotosAccountAccess.Read.Contains(access) || client.BaseAddress is not { } address)
            return null;

        try
        {
            using var version = await ReadAsync(client, "api/server/version", ct);
            if (version is null || ReadVersion(version.RootElement) is not { } server)
                return null;
            if (server.Major != SupportedMajorVersion)
                return new CredentialVerification.Refused($"This Immich server runs version {server}, which Taylor OS doesn't support. "
                    + $"Taylor OS supports Immich {SupportedMajorVersion}.x.");

            using var key = await ReadAsync(client, "api/api-keys/me", ct);
            if (key is null || ReadPermissions(key.RootElement) is not { } permissions)
                return null;
            if (CheckPermissions(permissions) is { } refusal)
                return refusal;

            using var user = await ReadAsync(client, "api/users/me", ct);
            if (user is null || user.RootElement.ValueKind != JsonValueKind.Object
                || !user.RootElement.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(id.GetString()))
                return null;

            var identity = SHA256.HashData(Encoding.UTF8.GetBytes($"{address.AbsoluteUri}\n{id.GetString()}"));
            return new CredentialVerification.Accepted(new(Convert.ToHexString(identity), Kind.Label));
        }
        catch (JsonException)
        {
            return null;
        }
        catch (AccountProviderException ex) when (ex.Failure is AccountProviderFailure.ReconnectRequired or AccountProviderFailure.Transient)
        {
            return new CredentialVerification.Refused(ex.Failure == AccountProviderFailure.ReconnectRequired
                ? "Immich rejected the API key. Create a new key in Immich and enter it here."
                : "Immich is temporarily unavailable. Try again when the server is reachable.");
        }
    }

    public async Task<ProviderAccount?> VerifyAsync(HttpClient client, ConnectedAccountAccess access, CancellationToken ct) =>
        await CheckAsync(client, access, ct) is CredentialVerification.Accepted accepted ? accepted.Profile : null;

    private static CredentialVerification.Refused? CheckPermissions(IReadOnlyCollection<string> permissions)
    {
        var extra = permissions.Except(RequiredPermissions, StringComparer.Ordinal).ToArray();
        if (extra.Length != 0)
            return new($"This API key has more access than Taylor OS needs ({Describe(extra)}). "
                + $"Create a key with only these permissions: {string.Join(", ", RequiredPermissions)}.");

        var missing = RequiredPermissions.Except(permissions, StringComparer.Ordinal).ToArray();
        return missing.Length == 0 ? null
            : new($"This API key is missing permissions Taylor OS needs: {string.Join(", ", missing)}. "
                + $"Create a key with only these permissions: {string.Join(", ", RequiredPermissions)}.");
    }

    // Permission names come from the server, so only show ones that look like Immich permission names.
    private static string Describe(IReadOnlyList<string> permissions)
    {
        var named = permissions.Where(IsPermissionName).Take(MaxListedPermissions).ToArray();
        var others = permissions.Count - named.Length;
        return others == 0 ? string.Join(", ", named)
            : named.Length == 0 ? "other permissions"
            : $"{string.Join(", ", named)} and {others} more";
    }

    private static bool IsPermissionName(string value) =>
        value.Length is > 0 and <= 64 && value.All(c => char.IsAsciiLetter(c) || c == '.');

    private static ServerVersion? ReadVersion(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && ReadComponent(root, "major") is { } major
        && ReadComponent(root, "minor") is { } minor && ReadComponent(root, "patch") is { } patch
            ? new(major, minor, patch) : null;

    private static int? ReadComponent(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number) && number >= 0 ? number : null;

    private static string[]? ReadPermissions(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("permissions", out var permissions)
            || permissions.ValueKind != JsonValueKind.Array)
            return null;
        var values = new List<string>();
        foreach (var permission in permissions.EnumerateArray())
        {
            if (permission.ValueKind != JsonValueKind.String)
                return null;
            values.Add(permission.GetString()!);
        }
        return [.. values.Distinct(StringComparer.Ordinal)];
    }

    private static async Task<JsonDocument?> ReadAsync(HttpClient client, string path, CancellationToken ct)
    {
        using var response = await client.GetAsync(path, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        if ((int)response.StatusCode >= 500)
            throw new AccountProviderException(AccountProviderFailure.Transient);
        if (!response.IsSuccessStatusCode)
            return null;

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    private sealed record ServerVersion(int Major, int Minor, int Patch)
    {
        public override string ToString() => $"{Major}.{Minor}.{Patch}";
    }
}
