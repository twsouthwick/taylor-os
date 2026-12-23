// From the Microsoft.Extensions.Features package, not the ASP.NET Core framework.
using Microsoft.AspNetCore.Http.Features;
using TayOs.Services;

namespace TayOs.Accounts;

/// <summary>What a connection grants Taylor OS. Stored as an integer; never renumber.</summary>
[Flags]
public enum ConnectedAccountAccess
{
    None = 0,
    MailRead = 1,
    CalendarRead = 2,
    MailWrite = 4,
    CalendarWrite = 8,

    All = MailRead | CalendarRead | MailWrite | CalendarWrite,
}

public static class ConnectedAccountAccessExtensions
{
    extension(ConnectedAccountAccess access)
    {
        public ConnectedAccountAccess IncludingReads() =>
            access | (access.HasFlag(ConnectedAccountAccess.MailWrite) ? ConnectedAccountAccess.MailRead : 0)
                | (access.HasFlag(ConnectedAccountAccess.CalendarWrite) ? ConnectedAccountAccess.CalendarRead : 0);
    }
}

/// <summary>A connection's delegated tokens and the app registration they were issued to.</summary>
public sealed record DelegatedTokens(string AccessToken, string RefreshToken, DateTimeOffset ExpiresAtUtc, string ClientId)
{
    public override string ToString() => nameof(DelegatedTokens);
}

/// <summary>The signed-in provider account: its stable subject and a display name. Untrusted provider text.</summary>
public sealed record ProviderAccount(string Id, string DisplayName);

/// <summary>A connected account's stored grant: its provider identity, tokens and granted access.</summary>
public sealed record AccountGrant(
    string ConnectionId, string Provider, string ProviderAccountId, Guid Revision, DelegatedTokens Tokens, byte[] ProtectedTokens,
    ConnectedAccountAccess Access,
    string? DisplayName = null)
{
    public override string ToString() => $"{nameof(AccountGrant)} {{ {Provider} }}";
}

/// <summary>
/// The OAuth data one configured provider gives the host: its client, its standard OAuth 2.0 and OpenID Connect endpoints,
/// the scopes the connect flow itself needs and any extra authorization parameters. The host runs the code exchange with
/// PKCE, the user info read and token refresh with it; providers never run OAuth themselves.
/// </summary>
public sealed record AccountProviderRegistration(
    AccountProviderKind Kind, string ClientId, string ClientSecret,
    string AuthorizationEndpoint, string TokenEndpoint, string UserInfoEndpoint,
    IReadOnlyList<string> SignInScopes, IReadOnlyDictionary<string, string> AuthorizationParameters)
{
    public string? PermissionsUrl { get; init; }
    public string? PersonalPermissionsUrl { get; init; }

    // Never print the client secret.
    public override string ToString() => $"{nameof(AccountProviderRegistration)} {{ {Kind} }}";
}

/// <summary>
/// A provider's configuration: a registration when it's valid, the names of the settings to fix when some are set but not
/// valid, or neither when the provider isn't configured at all.
/// </summary>
public sealed record AccountProviderConfiguration(
    AccountProviderKind Kind, AccountProviderRegistration? Registration, IReadOnlyList<string> InvalidSettings)
{
    public bool IsConfigured => Registration is not null || InvalidSettings.Count > 0;

    public static AccountProviderConfiguration NotConfigured(AccountProviderKind kind) => new(kind, null, []);

    public static AccountProviderConfiguration Valid(AccountProviderRegistration registration) => new(registration.Kind, registration, []);

    public static AccountProviderConfiguration Invalid(AccountProviderKind kind, IReadOnlyList<string> settings) => new(kind, null, settings);
}

/// <summary>
/// One account provider, such as Microsoft Graph or Google. It owns its kind and binds the features a connected account
/// has. Register one per provider, keyed by <see cref="AccountProviderKind.Id"/>.
/// </summary>
public interface IAccountProvider
{
    AccountProviderKind Kind { get; }

    /// <summary>Read-only account feature metadata for saved data, available even after disconnecting.</summary>
    IFeatureCollection Metadata => ReadOnlyFeatureCollection.Empty;

    /// <summary>Adds the features this provider implements that <paramref name="binding"/> allows.</summary>
    void BindFeatures(AccountBinding binding, IFeatureCollection features);
}

/// <summary>A delegated access token that refreshes before it expires, and at most once after a rejection.</summary>
public interface IAccessTokenSource
{
    bool CanRetryRejected { get; }
    Task<string> GetAsync(CancellationToken ct);
    Task<string> RefreshAsync(CancellationToken ct);
}

/// <summary>
/// What a provider binds the current user's account from: its stored grant, a token source, an HTTP client and the services
/// its features use. Features own auth through <see cref="Tokens"/>, so their methods take no client or token.
/// </summary>
/// <param name="allows">Whether the grant, the owner's settings and the registered components allow a feature.</param>
/// <param name="isCurrentClient">Whether the grant was issued to the app registration that is configured now.</param>
public sealed class AccountBinding(AccountGrant grant, IAccessTokenSource tokens, HttpClient http, Func<Type, bool> allows,
    IServiceProvider services, bool isCurrentClient)
{
    public AccountGrant Grant => grant;
    public IAccessTokenSource Tokens => tokens;

    /// <summary>The client the account's provider requests share, including token refresh.</summary>
    public HttpClient Http => http;
    public IServiceProvider Services => services;

    /// <summary>True when the grant was issued to the app registration that is configured now.</summary>
    public bool IsCurrentClient => isCurrentClient;

    /// <summary>
    /// True when the account may have <paramref name="feature"/>: its grant includes the scopes the feature needs, a
    /// registered component uses it and the owner's settings allow it. A feature the host doesn't know is never allowed.
    /// </summary>
    public bool Allows(Type feature) => allows(feature);
}

/// <summary>How a provider request failed, for mail and calendar alike.</summary>
/// <remarks><see cref="NotFound"/> means the requested resource, such as a synced mail folder, no longer exists.</remarks>
public enum AccountProviderFailure { ReconnectRequired, Throttled, Transient, CursorExpired, Incomplete, NotFound }

/// <summary>A provider request failed. The message is only the failure kind, never provider text.</summary>
public sealed class AccountProviderException(AccountProviderFailure failure) : Exception(failure.ToString())
{
    public AccountProviderFailure Failure { get; } = failure;

    /// <summary>The JSON path of an unreadable token response field, when that's why the request failed.</summary>
    public string? InvalidTokenResponsePath { get; init; }
}

/// <summary>The shared base for account providers: their kind and feature binding.</summary>
public abstract class AccountProviderBase : IAccountProvider
{
    public abstract AccountProviderKind Kind { get; }

    public virtual IFeatureCollection Metadata => ReadOnlyFeatureCollection.Empty;

    public abstract void BindFeatures(AccountBinding binding, IFeatureCollection features);

    /// <summary>Sets <typeparamref name="TFeature"/> from <paramref name="create"/> when the binding allows it and it isn't null.</summary>
    protected static void Bind<TFeature>(AccountBinding binding, IFeatureCollection features, Func<TFeature?> create)
        where TFeature : class
    {
        if (binding.Allows(typeof(TFeature)) && create() is { } feature)
        {
            features.Set(feature);
        }
    }
}

public static class AccessTokenSourceExtensions
{
    /// <summary>Runs a provider read, refreshing a rejected token once and retrying.</summary>
    public static async Task<T> ReadWithRetryAsync<T>(this IAccessTokenSource tokens, Func<string, Task<T>> read, CancellationToken ct)
    {
        var token = await tokens.GetAsync(ct);
        try
        {
            return await read(token);
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired && tokens.CanRetryRejected)
        {
            return await read(await tokens.RefreshAsync(ct));
        }
    }
}
