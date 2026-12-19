using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Http.Features;

namespace TayOs.Services;

/// <summary>
/// One account provider, such as Microsoft Graph or Google. It owns its kind and label, the sign-in scopes the connect flow
/// asks for, the OAuth code exchange and user info, and binds the features a connected account of this provider has.
/// Register one per provider, keyed by <see cref="AccountProviderKind.Id"/>.
/// </summary>
internal interface IAccountProvider
{
    AccountProviderKind Kind { get; }

    /// <summary>The scopes the connect flow itself needs. Components add their feature scopes through <see cref="ConnectedAccountScopeOptions"/>.</summary>
    IReadOnlyList<string> SignInScopes { get; }

    /// <summary>Every feature this provider can bind, whether or not a given account has it.</summary>
    IReadOnlyCollection<Type> SupportedFeatures { get; }

    Task<OAuthTokenResponse> ExchangeCodeAsync(Guid ownerId, HttpClient client, OAuthOptions options,
        OAuthCodeExchangeContext exchange, CancellationToken ct);

    /// <summary>Reads the signed-in account. Null when the provider didn't return a usable stable subject.</summary>
    Task<ProviderAccount?> GetUserInfoAsync(Guid ownerId, HttpClient client, string endpoint, string accessToken, CancellationToken ct);

    /// <summary>Adds the features <paramref name="binding"/> allows. Add only those this provider supports.</summary>
    void BindFeatures(AccountBinding binding, IFeatureCollection features);
}

/// <summary>A delegated access token that refreshes before it expires, and at most once after a rejection.</summary>
internal interface IAccessTokenSource
{
    bool CanRetryRejected { get; }
    Task<string> GetAsync(CancellationToken ct);
    Task<string> RefreshAsync(CancellationToken ct);
}

/// <summary>
/// What a provider binds one owner's account from: its stored grant, a token source and the services its features use.
/// Features own auth through <see cref="Tokens"/>, so their methods take no client or token.
/// </summary>
internal sealed class AccountBinding(Guid ownerId, AccountGrant grant, IAccessTokenSource tokens, HttpClient mailClient,
    ConnectedAccountScopes scopes, IServiceProvider services, ConnectedAccountRegistration? registration = null)
{
    public Guid OwnerId => ownerId;
    public AccountGrant Grant => grant;
    public IAccessTokenSource Tokens => tokens;

    /// <summary>The client mail features and token refresh share, as Inbox sync and cleanup do today.</summary>
    public HttpClient MailClient => mailClient;
    public IServiceProvider Services => services;

    /// <summary>True when the grant includes <paramref name="capability"/> and a registered component uses it.</summary>
    public bool Allows(ConnectedAccountCapabilities capability) =>
        grant.Capabilities.HasFlag(capability) && scopes.Supports(grant.Provider, capability);

    /// <summary>
    /// True when the grant includes <paramref name="capability"/> and a registered component asks for
    /// <paramref name="scope"/> as part of it. Stored grants don't keep their scope list, so this relies on the capability
    /// having been recorded when all of its registered scopes were granted; a grant from before a component was registered
    /// fails at the provider and needs a reconnect.
    /// </summary>
    public bool Allows(ConnectedAccountCapabilities capability, string scope) =>
        Allows(capability) && scopes.Includes(grant.Provider, capability, scope);

    /// <summary>True when the grant was issued to the app registration that is configured now.</summary>
    public bool IsCurrentClient => registration is not null && registration.ClientId == grant.Tokens.ClientId;

    /// <summary>True when the owner enabled cleanup, which grants its write scope, and a component registered that scope.</summary>
    public bool AllowsCleanup =>
        grant.CleanupEnabled && Allows(ConnectedAccountCapabilities.Mail) && scopes.Cleanup(grant.Provider).Length > 0;
}

/// <summary>The standard OAuth 2.0 code exchange with PKCE and OpenID Connect user info, shared by both providers.</summary>
internal abstract class OAuthAccountProvider : IAccountProvider
{
    protected static readonly Type[] Features =
        [typeof(IInboxChangesFeature), typeof(IConversationFeature), typeof(ICalendarReadFeature), typeof(IMailMoveFeature)];

    public abstract AccountProviderKind Kind { get; }
    public abstract IReadOnlyList<string> SignInScopes { get; }
    public virtual IReadOnlyCollection<Type> SupportedFeatures => Features;

    public async Task<OAuthTokenResponse> ExchangeCodeAsync(
        Guid ownerId, HttpClient client, OAuthOptions options, OAuthCodeExchangeContext exchange, CancellationToken ct)
    {
        if (!exchange.Properties.Items.Remove(OAuthConstants.CodeVerifierKey, out var verifier) || string.IsNullOrEmpty(verifier))
        {
            return Rejected();
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, options.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["client_id"] = options.ClientId,
                ["client_secret"] = options.ClientSecret,
                ["redirect_uri"] = exchange.RedirectUri,
                ["code"] = exchange.Code,
                [OAuthConstants.CodeVerifierKey] = verifier
            })
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await client.SendAsync(request, ct);
        ProviderResponses.ThrowIfUnavailable(response);
        if (!response.IsSuccessStatusCode)
        {
            return Rejected();
        }

        using var body = await response.Content.ReadAsStreamAsync(ct);
        var json = await JsonDocument.ParseAsync(body, cancellationToken: ct);
        if (json.RootElement.ValueKind != JsonValueKind.Object || json.RootElement.TryGetProperty("error", out _))
        {
            json.Dispose();
            return Rejected();
        }
        return OAuthTokenResponse.Success(json);
    }

    public async Task<ProviderAccount?> GetUserInfoAsync(Guid ownerId, HttpClient client, string endpoint, string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await client.SendAsync(request, ct);
        ProviderResponses.ThrowIfUnavailable(response);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        }
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        using var body = await response.Content.ReadAsStreamAsync(ct);
        using var json = await JsonDocument.ParseAsync(body, cancellationToken: ct);
        var subject = ProviderResponses.ReadString(json.RootElement, "sub");
        if (subject is not { Length: > 0 and <= 255 } || subject.Any(c => c is <= ' ' or > '~'))
        {
            return null;
        }

        var email = DisplayText(ProviderResponses.ReadString(json.RootElement, "email"));
        var name = DisplayText(ProviderResponses.ReadString(json.RootElement, "name"));
        return new ProviderAccount(subject, email ?? name ?? "Connected account");
    }

    public abstract void BindFeatures(AccountBinding binding, IFeatureCollection features);

    /// <summary>Binds Inbox sync and conversation reads when the grant includes mail.</summary>
    protected static void BindMailReads(AccountBinding binding, IFeatureCollection features, InboxRead inbox, ConversationRead conversations)
    {
        if (binding.Allows(ConnectedAccountCapabilities.Mail))
        {
            features.Set<IInboxChangesFeature>(new InboxChangesFeature(binding, inbox));
            features.Set<IConversationFeature>(new ConversationFeature(binding, conversations));
        }
    }

    /// <summary>Binds cleanup moves when the owner enabled cleanup and the provider's cleanup writer is registered.</summary>
    protected void BindMailMove(AccountBinding binding, IFeatureCollection features)
    {
        if (binding.AllowsCleanup && binding.Services.GetKeyedService<IMailboxCleanupWriter>(Kind.Id) is { } writer)
        {
            features.Set<IMailMoveFeature>(new MailMoveFeature(binding, writer));
        }
    }

    /// <summary>Binds calendar reads when the grant includes them and calendar sync registered the provider's reader.</summary>
    protected static void BindCalendarRead(AccountBinding binding, IFeatureCollection features, CalendarRead? read)
    {
        if (binding.Allows(ConnectedAccountCapabilities.Calendar) && read is not null)
        {
            features.Set<ICalendarReadFeature>(new CalendarReadFeature(binding, read));
        }
    }

    private static string? DisplayText(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 256 && !value.Any(char.IsControl) ? value.Trim() : null;

    private static OAuthTokenResponse Rejected() =>
        OAuthTokenResponse.Failed(new InvalidOperationException("The provider rejected the code exchange."));
}

/// <summary>Outlook accounts, through Microsoft Graph.</summary>
internal sealed class GraphAccountProvider(TimeProvider time) : OAuthAccountProvider
{
    internal static readonly AccountProviderKind ProviderKind = new(ConnectedAccountProviders.Graph, "Outlook")
    {
        Service = "Microsoft"
    };
    internal static readonly string[] Scopes = ["openid", "profile", "email", "offline_access"];
    private static readonly Type[] GraphFeatures = [.. Features, typeof(ICalendarWriteFeature), typeof(IMessageLinkFeature)];

    public override AccountProviderKind Kind => ProviderKind;
    public override IReadOnlyList<string> SignInScopes => Scopes;
    public override IReadOnlyCollection<Type> SupportedFeatures => GraphFeatures;

    public override void BindFeatures(AccountBinding binding, IFeatureCollection features)
    {
        BindMailReads(binding, features, (client, request, ct) => GraphInboxReader.ReadAsync(client, request, time, ct),
            InboxConversationReader.GraphAsync);
        if (binding.Allows(ConnectedAccountCapabilities.Mail))
        {
            features.Set<IMessageLinkFeature>(OutlookMessageLink.Instance);
        }
        BindCalendarRead(binding, features,
            binding.Services.GetService<GraphCalendarProvider>() is { } reader ? reader.ReadCalendarsAsync : null);
        // Only Outlook supports calendar changes. They need the write scope the calendar grant includes.
        if (binding.Allows(ConnectedAccountCapabilities.Calendar, GraphCalendarChanges.WriteScope)
            && binding.Services.GetService<GraphCalendarChanges>() is { } changes)
        {
            features.Set<ICalendarWriteFeature>(new GraphCalendarWriteFeature(binding, changes));
        }
        BindMailMove(binding, features);
    }
}

/// <summary>Links to a message in Outlook on the web by its immutable ID, which Inbox sync requests.</summary>
internal sealed class OutlookMessageLink : IMessageLinkFeature
{
    public static readonly OutlookMessageLink Instance = new();

    public string WebLink(string messageId) => $"https://outlook.office.com/mail/inbox/id/{Uri.EscapeDataString(messageId)}";
}

/// <summary>Gmail and Google Calendar accounts.</summary>
internal sealed class GoogleAccountProvider : OAuthAccountProvider
{
    internal static readonly AccountProviderKind ProviderKind = new(ConnectedAccountProviders.Google, "Gmail")
    {
        Service = "Google",
        CalendarLabel = "Google"
    };
    internal static readonly string[] Scopes = ["openid", "profile", "email"];

    public override AccountProviderKind Kind => ProviderKind;
    public override IReadOnlyList<string> SignInScopes => Scopes;

    public override void BindFeatures(AccountBinding binding, IFeatureCollection features)
    {
        BindMailReads(binding, features, GmailInboxReader.ReadAsync, InboxConversationReader.GmailAsync);
        BindCalendarRead(binding, features,
            binding.Services.GetService<GoogleCalendarProvider>() is { } reader ? reader.ReadCalendarsAsync : null);
        BindMailMove(binding, features);
    }
}

internal static class AccountProviderKinds
{
    public static readonly IReadOnlyList<AccountProviderKind> All = [GraphAccountProvider.ProviderKind, GoogleAccountProvider.ProviderKind];

    public static AccountProviderKind? Find(string? id) => All.SingleOrDefault(kind => kind.Id == id);
}
