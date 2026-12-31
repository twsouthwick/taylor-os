using System.Text.Json;
// From the Microsoft.Extensions.Features package, not the ASP.NET Core framework.
using Microsoft.AspNetCore.Http.Features;
using TayOs.Services;

namespace TayOs.Accounts;

/// <summary>A connection's delegated tokens and the app registration they were issued to.</summary>
public sealed record DelegatedTokens(string AccessToken, string RefreshToken, DateTimeOffset ExpiresAtUtc, string ClientId)
{
    public override string ToString() => nameof(DelegatedTokens);
}

/// <summary>The signed-in provider account: its stable subject and a display name. Untrusted provider text.</summary>
public sealed record ProviderAccount(string Id, string DisplayName);

/// <summary>A connected account's stored grant: its provider identity, tokens and granted access.</summary>
public sealed record AccountGrant
{
    private DelegatedTokens? _tokens;
    private byte[]? _protectedTokens;

    public AccountGrant(string ConnectionId, string Provider, string ProviderAccountId, Guid Revision,
        DelegatedTokens Tokens, byte[] ProtectedTokens, ConnectedAccountAccess Access, string? DisplayName = null)
        : this(ConnectionId, Provider, ProviderAccountId, Revision, Access, DisplayName)
    {
        _tokens = Tokens;
        _protectedTokens = ProtectedTokens;
    }

    public AccountGrant(string connectionId, string provider, string providerAccountId, Guid revision,
        ConnectedAccountAccess access, string? displayName, ServerAccountCredential credential, bool credentialRejected)
        : this(connectionId, provider, providerAccountId, revision, access, displayName)
    {
        Credential = credential;
        CredentialRejected = credentialRejected;
    }

    private AccountGrant(string connectionId, string provider, string providerAccountId, Guid revision,
        ConnectedAccountAccess access, string? displayName) =>
        (ConnectionId, Provider, ProviderAccountId, Revision, Access, DisplayName) =
        (connectionId, provider, providerAccountId, revision, access, displayName);

    /// <summary>Creates a provider-managed grant with no external credentials.</summary>
    public AccountGrant(string connectionId, AccountProviderKind provider, Guid revision,
        ConnectedAccountAccess access, string displayName)
        : this(connectionId, provider.Id, connectionId, revision, access, displayName) => LocalProvider = provider;

    /// <summary>Retains connection metadata when its saved sign-in cannot be read. Contains no credential or provider row.</summary>
    public static AccountGrant Unreadable(string connectionId, string provider, Guid revision,
        ConnectedAccountAccess access, string? displayName) =>
        new(connectionId, provider, string.Empty, revision, access, displayName) { IsUnreadable = true };

    public string ConnectionId { get; init; }
    public string Provider { get; init; }
    public string ProviderAccountId { get; init; }
    public Guid Revision { get; init; }
    public ConnectedAccountAccess Access { get; init; }
    public string? DisplayName { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public ServerAccountCredential? Credential { get; }
    public bool CredentialRejected { get; }
    public bool IsUnreadable { get; private init; }
    public AccountProviderKind? LocalProvider { get; }
    public DelegatedTokens Tokens
    {
        get => _tokens ?? throw new InvalidOperationException("This grant has no delegated tokens.");
        init => _tokens = value;
    }
    public byte[] ProtectedTokens
    {
        get => _protectedTokens ?? throw new InvalidOperationException("This grant has no protected tokens.");
        init => _protectedTokens = value;
    }

    public void Deconstruct(out string ConnectionId, out string Provider, out string ProviderAccountId, out Guid Revision,
        out DelegatedTokens Tokens, out byte[] ProtectedTokens, out ConnectedAccountAccess Access, out string? DisplayName) =>
        (ConnectionId, Provider, ProviderAccountId, Revision, Tokens, ProtectedTokens, Access, DisplayName) =
        (this.ConnectionId, this.Provider, this.ProviderAccountId, this.Revision, this.Tokens, this.ProtectedTokens, this.Access, this.DisplayName);

    /// <summary>The provider's own binding data, normally the row the grant was read from. Only the account context exposes it.</summary>
    public object? ProviderRow { get; init; }

    public override string ToString() => $"{nameof(AccountGrant)} {{ {Provider} }}";
}

/// <summary>
/// The OAuth data one configured provider gives the host: its client, its standard OAuth 2.0 and OpenID Connect endpoints,
/// the scopes the connect flow itself needs and any extra authorization parameters. The host runs the code exchange with
/// PKCE, the profile read and token refresh with it; providers never run OAuth themselves.
/// </summary>
public sealed record AccountProviderRegistration(
    AccountProviderKind Kind, string ClientId, string ClientSecret,
    string AuthorizationEndpoint, string TokenEndpoint, string UserInfoEndpoint,
    IReadOnlyList<string> SignInScopes, IReadOnlyDictionary<string, string> AuthorizationParameters)
{
    public string? PermissionsUrl { get; init; }
    public string? PersonalPermissionsUrl { get; init; }

    /// <summary>Overrides the OpenID Connect user info read. When set, <see cref="UserInfoEndpoint"/> is ignored.</summary>
    public OAuthAccountProfile? Profile { get; init; }

    /// <summary>Separates scopes reported in the token response, not scopes sent in the authorization request.</summary>
    public char GrantedScopeDelimiter { get; init; } = ' ';

    // Never print the client secret.
    public override string ToString() => $"{nameof(AccountProviderRegistration)} {{ {Kind} }}";
}

/// <summary>A provider-owned parser for the token response and, optionally, a separate JSON profile response.</summary>
/// <param name="Read">Returns a stable ID and display name, or null for an invalid profile. The first argument is
/// sensitive token JSON and the second is the endpoint response (null if no endpoint is configured).
/// Do not retain, log or include either JSON value in errors or in the returned profile.</param>
public sealed record OAuthAccountProfile(Func<JsonElement, JsonElement?, ProviderAccount?> Read)
{
    /// <summary>The absolute HTTPS endpoint the host reads with the access token, or null for a token-only profile.</summary>
    public Uri? Endpoint { get; init; }

    /// <summary>Extra headers for the profile endpoint only. Authentication and routing are controlled by the host.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

    public override string ToString() => nameof(OAuthAccountProfile);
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
/// One account provider, such as Microsoft Graph or Google. It owns its kind and registration; its features come from its
/// <see cref="IFeatureProvider{TContext}"/> link for <see cref="IAccountFeatureContext"/>. Register one per provider, keyed
/// by <see cref="AccountProviderKind.Id"/>.
/// </summary>
public interface IAccountProvider
{
    AccountProviderKind Kind { get; }
}

/// <summary>A delegated access token that refreshes before it expires, and at most once after a rejection.</summary>
public interface IAccessTokenSource
{
    bool CanRetryRejected { get; }
    Task<string> GetAsync(CancellationToken ct);
    Task<string> RefreshAsync(CancellationToken ct);
}

/// <summary>
/// What the links of the account chain bind a connected account's features from: what its grant allows, a token source, an
/// HTTP client and the provider's own row. Features own auth through <see cref="Tokens"/>, so their methods take no client
/// or token. Only the chain sees the context; <see cref="IConnectedAccount"/> never exposes it.
/// </summary>
public interface IAccountFeatureContext : IFeatureContext<IConnectedAccount>
{
    /// <summary>What the stored grant allows.</summary>
    ConnectedAccountAccess Access { get; }

    /// <summary>The stored grant's revision, which writes fence on.</summary>
    Guid Revision { get; }

    IAccessTokenSource Tokens { get; }

    /// <summary>The provider client. For credential accounts it is already authenticated and bound to the server's origin.</summary>
    HttpClient Http { get; }

    /// <summary>True when the grant was issued to the app registration that is configured now.</summary>
    bool IsCurrentClient { get; }

    /// <summary>
    /// True when the account may have <paramref name="feature"/>: its grant includes the scopes the feature needs and a
    /// registered component uses it. A feature no scope request names is never allowed.
    /// </summary>
    bool Allows(Type feature);

    /// <summary>
    /// The provider's own binding data for the account, or null when it isn't a <typeparamref name="TRow"/>. Types are
    /// internal to their provider, so a provider link binds only its own accounts and stands aside for every other one.
    /// </summary>
    TRow? ProviderRow<TRow>() where TRow : class;
}

public static class AccountFeatureContextExtensions
{
    extension(IAccountFeatureContext context)
    {
        /// <summary>
        /// Sets <typeparamref name="TFeature"/> from <paramref name="create"/> when the context allows it and it isn't null.
        /// Returns whether it was set.
        /// </summary>
        public bool Bind<TFeature>(Func<TFeature?> create) where TFeature : class
        {
            if (context.Allows(typeof(TFeature)) && create() is { } feature)
            {
                context.Host.Features.Set(feature);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Removes <typeparamref name="TFeature"/> and, when it was bound, records it in <see cref="AccountFeatureDenials"/>
        /// so consumers can tell a denial from a missing capability. A denial isn't an authorization check: writes still
        /// check the grant when they commit.
        /// </summary>
        public void Deny<TFeature>() where TFeature : class
        {
            var features = context.Host.Features;
            if (features.Get<TFeature>() is null)
            {
                return;
            }
            features.Set<TFeature>(null);
            var denied = features.Get<AccountFeatureDenials>()?.Features ?? new HashSet<Type>();
            features.Set(new AccountFeatureDenials(new HashSet<Type>(denied) { typeof(TFeature) }));
        }
    }
}

/// <summary>How a provider request failed, for mail and calendar alike.</summary>
/// <remarks><see cref="NotFound"/> means the requested resource, such as a synced mail folder, no longer exists.</remarks>
public enum AccountProviderFailure { ReconnectRequired, Throttled, Transient, CursorExpired, Incomplete, NotFound, ConnectionChanged }

/// <summary>A provider request failed. The message is only the failure kind, never provider text.</summary>
public sealed class AccountProviderException(AccountProviderFailure failure) : Exception(failure.ToString())
{
    public AccountProviderFailure Failure { get; } = failure;

    /// <summary>The JSON path of an unreadable token response field, when that's why the request failed.</summary>
    public string? InvalidTokenResponsePath { get; init; }

    /// <summary>An owner-safe detail about the failure, when the provider has one. It never changes <see cref="Exception.Message"/>.</summary>
    public AccountProviderFailureDetail? Detail { get; init; }
}

/// <summary>
/// An owner-safe failure detail. It holds only a validated source ID that the provider also uses as the
/// source's stored ID. A module shows it only after matching that ID to a source the owner already sees.
/// </summary>
public sealed class AccountProviderFailureDetail
{
    public const int MaxSourceIdLength = 128;

    private AccountProviderFailureDetail(string sourceId) => SourceId = sourceId;

    /// <summary>The stored ID of the source that no longer exists or has no state.</summary>
    public string SourceId { get; }

    /// <summary>A source the provider listed has no state. Throws when the ID isn't a plain identifier.</summary>
    public static AccountProviderFailureDetail MissingSource(string sourceId)
    {
        if (string.IsNullOrEmpty(sourceId) || sourceId.Length > MaxSourceIdLength || !sourceId.All(IsIdChar))
            throw new ArgumentException("A source ID must be 1 to 128 letters, digits, '.', '_', ':' or '-'.", nameof(sourceId));
        return new(sourceId);
    }

    /// <summary>The fixed owner text for this detail, naming the source by the name the owner already sees.</summary>
    public string Describe(string sourceName)
    {
        var name = new string([.. sourceName.Select(c => char.IsControl(c) ? ' ' : c)]).Trim();
        return $"The source \"{name}\" no longer exists or has no state in the provider. Remove or disable it there, then refresh.";
    }

    public override string ToString() => nameof(MissingSource);

    private static bool IsIdChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-';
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
