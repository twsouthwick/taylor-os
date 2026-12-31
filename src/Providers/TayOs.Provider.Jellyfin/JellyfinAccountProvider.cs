using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using TayOs.Accounts;
using TayOs.Images;
using TayOs.Media;
using TayOs.Services;

namespace TayOs.Provider.Jellyfin;

internal sealed class JellyfinAccountProvider : ICredentialAccountExchange
{
    private const string ClientMetadata = "MediaBrowser Client=\"Taylor OS\", Device=\"Taylor OS\", Version=\"1\"";

    internal static readonly AccountProviderKind ProviderKind = new("jellyfin", "Jellyfin")
    {
        AccountTypeHint = "Sign in with your own Jellyfin username and password. A non-administrator account is recommended."
    };

    internal static readonly AccountCredentialField[] Fields =
    [
        new("server", "Server address", AccountCredentialFieldKind.Address)
        {
            Help = "Enter the Jellyfin base URL, including the port and any base path."
        },
        new("username", "Username", AccountCredentialFieldKind.Text),
        new("password", "Password", AccountCredentialFieldKind.Secret)
    ];

    public AccountProviderKind Kind => ProviderKind;
    public bool UsesKey => false;

    public ServerAccountCredential? Validate(IReadOnlyDictionary<string, string> fields)
    {
        if (!fields.TryGetValue("server", out var server) || server.Any(char.IsControl)
            || !Uri.TryCreate(server.Trim(), UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https")
            || address.Host.Length == 0 || address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0
            || !TryGetSignIn(fields, out _, out _))
            return null;

        var baseAddress = new UriBuilder(address) { Path = address.AbsolutePath.TrimEnd('/') + "/" }.Uri;
        // Separate connections must not share a Jellyfin device session.
        return new(baseAddress, $"{ClientMetadata}, DeviceId=\"{Guid.NewGuid():N}\"");
    }

    public async Task<ServerAccountCredential?> ExchangeAsync(HttpClient client, IReadOnlyDictionary<string, string> fields,
        CancellationToken ct)
    {
        if (client.BaseAddress is not { } address || !TryGetSignIn(fields, out var username, out var password))
            return null;

        using var response = await client.PostAsJsonAsync("Users/AuthenticateByName", new { Username = username, Pw = password }, ct);
        var result = await ReadSuccessfulAsync<SignInResult>(response, ct);
        if (result?.AccessToken is not { Length: > 0 and <= 256 } token
            || !token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return null;

        return new(address, $"{ClientMetadata}, Token=\"{token}\"");
    }

    public async Task<ProviderAccount?> VerifyAsync(HttpClient client, ConnectedAccountAccess access, CancellationToken ct) =>
        access == MediaAccountAccess.Read ? (await ReadCurrentUserAsync(client, ct))?.Profile : null;

    public async Task<CredentialVerification?> CheckAsync(HttpClient client, ConnectedAccountAccess access, CancellationToken ct)
    {
        if (access != MediaAccountAccess.Read || await ReadCurrentUserAsync(client, ct) is not { } verified)
            return null;

        return verified.IsAdministrator
            ? new CredentialVerification.Confirm(verified.Profile,
                "This Jellyfin user is an administrator. Jellyfin tokens are unscoped, so this token isn't limited to read access " +
                "and can change the server. Use a non-administrator account if possible.")
            : new CredentialVerification.Accepted(verified.Profile);
    }

    internal static async Task<(ProviderAccount Profile, bool IsAdministrator)?> ReadCurrentUserAsync(HttpClient client, CancellationToken ct)
    {
        using var response = await client.GetAsync("Users/Me", ct);
        var user = await ReadSuccessfulAsync<UserProfile>(response, ct);
        if (user is not { Policy.IsAdministrator: bool isAdministrator }
            || !Guid.TryParse(user.Id, out var id) || id == Guid.Empty
            || !Guid.TryParse(user.ServerId, out var serverId) || serverId == Guid.Empty)
            return null;

        return (new ProviderAccount($"{serverId:N}:{id:N}", ProviderKind.Label), isAdministrator);
    }

    private static async Task<T?> ReadSuccessfulAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        if ((int)response.StatusCode >= 500)
            throw new AccountProviderException(AccountProviderFailure.Transient);
        if (!response.IsSuccessStatusCode)
            return default;

        try
        {
            return await response.Content.ReadFromJsonAsync<T>(ct);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static bool TryGetSignIn(IReadOnlyDictionary<string, string> fields, out string? username, out string? password)
    {
        fields.TryGetValue("username", out username);
        fields.TryGetValue("password", out password);
        return username is { Length: <= 4096 } && !string.IsNullOrWhiteSpace(username)
            && password is { Length: <= 4096 } && !string.IsNullOrWhiteSpace(password);
    }

    private sealed record SignInResult(string? AccessToken);
    private sealed record UserProfile(string? Id, string? ServerId, UserPolicy? Policy);
    private sealed record UserPolicy(bool? IsAdministrator);
}

internal sealed class JellyfinAccountLink : IFeatureProvider<IAccountFeatureContext>
{
    public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        if (context.ProviderRow<JellyfinAccountRow>() is { } row)
        {
            context.Bind<ICredentialConnectionCheck>(() => new JellyfinConnectionCheck(context.Http));
            context.Bind<IMediaLibraryReader>(() => JellyfinMediaReader.For(context.Http, row.ProviderAccountId));
            context.Bind<IAccountImageFeature>(() => new JellyfinImageFeature(context.Http));
        }
        return next();
    }
}

internal sealed class JellyfinConnectionCheck(HttpClient client) : ICredentialConnectionCheck
{
    public async Task<bool> CheckAsync(CancellationToken ct) =>
        await JellyfinAccountProvider.ReadCurrentUserAsync(client, ct) is not null;
}
