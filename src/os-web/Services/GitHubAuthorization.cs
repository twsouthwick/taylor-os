using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TayOs.Data;

namespace TayOs.Services;

/// <summary>The GitHub App each user authorizes so Copilot runs under their own GitHub account (#56).</summary>
internal sealed record GitHubAppRegistration(string ClientId, string ClientSecret, string Origin)
{
    public const string Scheme = "GitHubCopilot";
    public const string CallbackPath = "/auth/github/callback";
    public const string AuthorizationEndpoint = "https://github.com/login/oauth/authorize";
    public const string TokenEndpoint = "https://github.com/login/oauth/access_token";
    public const string UserEndpoint = "https://api.github.com/user";

    public string CallbackUrl => Origin + CallbackPath;

    public bool MatchesOrigin(HttpRequest request) =>
        request.PathBase == PathString.Empty
        && string.Equals($"{request.Scheme}://{request.Host.Value}", Origin, StringComparison.Ordinal);

    public override string ToString() => $"GitHubAppRegistration {{ ClientId = {ClientId} }}";
}

internal sealed class GitHubAppSettings
{
    private const string ClientIdKey = "GITHUB_APP_CLIENT_ID";
    private const string ClientSecretKey = "GITHUB_APP_CLIENT_SECRET";
    private const string OriginKey = "TAYOS_CONNECTED_ACCOUNTS_ORIGIN";

    public GitHubAppRegistration? Registration { get; }
    public IReadOnlyList<string> Diagnostics { get; }

    public GitHubAppSettings(Func<string, string?> read)
    {
        var clientId = read(ClientIdKey);
        var secret = read(ClientSecretKey);
        if (clientId is null && secret is null)
        {
            Diagnostics = ["Copilot jobs are disabled until a GitHub App is configured. Set GITHUB_APP_CLIENT_ID and GITHUB_APP_CLIENT_SECRET."];
            return;
        }

        List<string> invalid = [];
        if (!IsCredential(clientId))
            invalid.Add(ClientIdKey);
        if (!IsCredential(secret))
            invalid.Add(ClientSecretKey);
        var origin = ConnectedAccountSettings.GetOrigin(read(OriginKey));
        if (origin is null)
            invalid.Add(OriginKey);
        if (invalid.Count != 0)
        {
            Diagnostics = [$"GitHub connections for Copilot are disabled. Set valid values for {string.Join(", ", invalid)}."];
            return;
        }

        Registration = new GitHubAppRegistration(clientId!, secret!, origin!);
        Diagnostics = [];
    }

    private static bool IsCredential(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length <= 256 && value.All(c => c is > ' ' and <= '~');
}

/// <summary>Parses GitHub App user-to-server token responses. Only expiring tokens with a refresh token are accepted.</summary>
internal static class GitHubTokenResponse
{
    public static GitHubUserTokens? Parse(JsonElement root, string clientId, DateTimeOffset now)
    {
        if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out _))
        {
            return null;
        }

        var access = ReadString(root, "access_token");
        var refresh = ReadString(root, "refresh_token");
        return IsToken(access) && IsToken(refresh)
            && string.Equals(ReadString(root, "token_type"), "bearer", StringComparison.OrdinalIgnoreCase)
            && ReadSeconds(root, "expires_in") is { } accessSeconds && ReadSeconds(root, "refresh_token_expires_in") is { } refreshSeconds
                ? new GitHubUserTokens(access!, now.AddSeconds(accessSeconds), refresh!, now.AddSeconds(refreshSeconds), clientId)
                : null;
    }

    private static bool IsToken(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length <= 1024 && value.All(c => c is > ' ' and <= '~');

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? ReadSeconds(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            || value.ValueKind == JsonValueKind.String
                && int.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out number))
            && number > 0 ? number : null;
}

internal enum GitHubRefreshStatus
{
    Refreshed,
    /// <summary>GitHub rejected the refresh token; only the user can authorize again.</summary>
    Rejected,
    /// <summary>GitHub couldn't be reached or answered unexpectedly; try again later.</summary>
    Unavailable
}

internal sealed record GitHubRefreshResult(GitHubRefreshStatus Status, GitHubUserTokens? Tokens = null);

internal interface IGitHubTokenClient
{
    Task<GitHubRefreshResult> RefreshAsync(GitHubAppRegistration app, string refreshToken, CancellationToken ct);
}

internal sealed class GitHubTokenClient(IHttpClientFactory clients, TimeProvider time) : IGitHubTokenClient
{
    internal const string HttpClientName = "github-oauth";

    public async Task<GitHubRefreshResult> RefreshAsync(GitHubAppRegistration app, string refreshToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, GitHubAppRegistration.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = app.ClientId,
                ["client_secret"] = app.ClientSecret,
                ["refresh_token"] = refreshToken
            })
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        try
        {
            using var response = await clients.CreateClient(HttpClientName).SendAsync(request, ct);
            if (response.StatusCode is HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
            {
                return new(GitHubRefreshStatus.Unavailable);
            }

            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            // GitHub answers a refused refresh with HTTP 200 and an "error" such as bad_refresh_token.
            return response.IsSuccessStatusCode && GitHubTokenResponse.Parse(json.RootElement, app.ClientId, time.GetUtcNow()) is { } tokens
                ? new(GitHubRefreshStatus.Refreshed, tokens)
                : new(GitHubRefreshStatus.Rejected);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException
            || exception is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return new(GitHubRefreshStatus.Unavailable);
        }
    }
}

/// <summary>
/// Supplies each owner's own stored GitHub App authorization, renewing it with the refresh token before it gets too
/// short-lived for a Copilot session. Refreshes for one owner are serialized because GitHub refresh tokens are
/// single-use; a refresh that loses a race to another writer uses the newer stored grant instead.
/// </summary>
internal sealed class StoredGitHubAuthorizationProvider(IGitHubAuthorizationStore store, IGitHubTokenClient tokens,
    GitHubAppRegistration app, TimeProvider time, ILogger<StoredGitHubAuthorizationProvider> logger) : IGitHubAuthorizationProvider
{
    /// <summary>Renew when less than this remains, so every session starts with comfortably more than an hour.</summary>
    internal static readonly TimeSpan RefreshBefore = TimeSpan.FromHours(2);
    private const int MaxAttempts = 3;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _refreshes = new();

    public async ValueTask<GitHubAuthorization> GetAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        if (Current(await ReadAsync(ownerId, cancellationToken)) is { } current)
        {
            return current;
        }

        var gate = _refreshes.GetOrAdd(ownerId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            // The process-local gate avoids a database lock per waiting job; the store lock covers other replicas.
            return await store.WithRefreshLockAsync(ownerId, ct => RefreshAsync(ownerId, ct), cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<GitHubAuthorization> RefreshAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var grant = await ReadAsync(ownerId, cancellationToken);
            if (Current(grant) is { } fresh)
            {
                return fresh;
            }

            if (grant.Tokens.RefreshTokenExpiresAtUtc <= time.GetUtcNow())
            {
                await store.MarkReconnectRequiredAsync(ownerId, grant.Revision, CancellationToken.None);
                throw new GitHubAuthorizationRequiredException();
            }

            var result = await tokens.RefreshAsync(app, grant.Tokens.RefreshToken, cancellationToken);
            switch (result.Status)
            {
                case GitHubRefreshStatus.Refreshed:
                    if (await store.SaveRefreshedTokensAsync(ownerId, grant, result.Tokens!, CancellationToken.None) is { } saved)
                    {
                        return ToAuthorization(saved.Tokens);
                    }

                    continue;
                case GitHubRefreshStatus.Rejected:
                    if (await store.GetGrantAsync(ownerId, cancellationToken) is { } latest
                        && !latest.ProtectedTokens.AsSpan().SequenceEqual(grant.ProtectedTokens))
                    {
                        continue;
                    }

                    logger.LogWarning("GitHub rejected a refresh for an owner's Copilot authorization; the owner must reconnect.");
                    await store.MarkReconnectRequiredAsync(ownerId, grant.Revision, CancellationToken.None);
                    throw new GitHubAuthorizationRequiredException();
                default:
                    // Keep using a token that still outlives a session; otherwise retry the job later.
                    return grant.Tokens.AccessTokenExpiresAtUtc - time.GetUtcNow() >= CopilotAgentFactory.MinimumTokenLifetime
                        ? ToAuthorization(grant.Tokens)
                        : throw new CopilotServiceException(CopilotFailure.Unavailable);
            }
        }

        throw new CopilotServiceException(CopilotFailure.Unavailable);
    }

    public async ValueTask RejectAsync(Guid ownerId, GitHubAuthorization authorization, CancellationToken cancellationToken)
    {
        if (await store.GetGrantAsync(ownerId, cancellationToken) is { } grant
            && string.Equals(grant.Tokens.AccessToken, authorization.AccessToken, StringComparison.Ordinal))
        {
            await store.MarkReconnectRequiredAsync(ownerId, grant.Revision, cancellationToken);
        }
    }

    private async Task<GitHubGrant> ReadAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var grant = await store.GetGrantAsync(ownerId, cancellationToken);
        if (grant is null || grant.ReconnectRequired)
        {
            throw new GitHubAuthorizationRequiredException();
        }

        // A grant issued to a different GitHub App registration can't be refreshed with this one; record that so
        // Accounts asks the owner to reconnect instead of still showing it as connected.
        if (!string.Equals(grant.Tokens.ClientId, app.ClientId, StringComparison.Ordinal))
        {
            await store.MarkReconnectRequiredAsync(ownerId, grant.Revision, CancellationToken.None);
            throw new GitHubAuthorizationRequiredException();
        }

        return grant;
    }

    private GitHubAuthorization? Current(GitHubGrant grant) =>
        grant.Tokens.AccessTokenExpiresAtUtc - time.GetUtcNow() >= RefreshBefore ? ToAuthorization(grant.Tokens) : null;

    private static GitHubAuthorization ToAuthorization(GitHubUserTokens tokens) =>
        new(tokens.AccessToken, tokens.AccessTokenExpiresAtUtc);
}

internal static partial class GitHubAuthorizationOAuth
{
    internal const string RoutePrefix = "/auth/github";

    public static void AddGitHubAuthorization(this WebApplicationBuilder builder) =>
        AddGitHubAuthorization(builder.Services, new GitHubAppSettings(Environment.GetEnvironmentVariable));

    internal static void AddGitHubAuthorization(IServiceCollection services, GitHubAppSettings settings)
    {
        services.AddSingleton(settings);
        services.TryAddSingleton<GitHubAuthorizationStore>();
        services.TryAddSingleton<IGitHubAuthorizationStore>(sp => sp.GetRequiredService<GitHubAuthorizationStore>());
        if (settings.Registration is not { } app)
        {
            return;
        }

        services.AddSingleton(app);
        services.AddHttpClient(GitHubTokenClient.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.TryAddSingleton<IGitHubTokenClient, GitHubTokenClient>();
        services.TryAddSingleton<IGitHubAuthorizationProvider, StoredGitHubAuthorizationProvider>();
        services.AddAuthentication().AddOAuth<OAuthOptions, GitHubAuthorizationOAuthHandler>(GitHubAppRegistration.Scheme, options =>
        {
            options.ClientId = app.ClientId;
            options.ClientSecret = app.ClientSecret;
            options.CallbackPath = GitHubAppRegistration.CallbackPath;
            options.AuthorizationEndpoint = GitHubAppRegistration.AuthorizationEndpoint;
            options.TokenEndpoint = GitHubAppRegistration.TokenEndpoint;
            options.UserInformationEndpoint = GitHubAppRegistration.UserEndpoint;
            options.BackchannelHttpHandler = new HttpClientHandler { AllowAutoRedirect = false };
            options.BackchannelTimeout = TimeSpan.FromSeconds(15);
            options.SignInScheme = OidcSignIn.CookieScheme;
            options.UsePkce = true;
            options.SaveTokens = false;
            options.RemoteAuthenticationTimeout = ConnectedAccountOAuth.FlowLifetime;
            options.CorrelationCookie.Name = "__Secure-TaylorOs-github-";
            options.CorrelationCookie.SecurePolicy = CookieSecurePolicy.Always;
            options.CorrelationCookie.SameSite = SameSiteMode.Lax;
            // GitHub App permissions come from the app registration, not OAuth scopes.
            options.AdditionalAuthorizationParameters["prompt"] = "select_account";
            options.AdditionalAuthorizationParameters["allow_signup"] = "false";
            options.Events.OnTicketReceived = context =>
            {
                // This is a delegation, not a sign-in. Never replace or attach tokens to the app session.
                context.HandleResponse();
                ReturnToAccounts(context.HttpContext, context.Properties?.Items[ConnectedAccountOAuth.OutcomeKey] ?? "github-failed");
                return Task.CompletedTask;
            };
            options.Events.OnRemoteFailure = context =>
            {
                context.HandleResponse();
                ReturnToAccounts(context.HttpContext, "github-failed");
                return Task.CompletedTask;
            };
        });
    }

    public static void MapGitHubAuthorization(this WebApplication app)
    {
        var settings = app.Services.GetRequiredService<GitHubAppSettings>();
        foreach (var diagnostic in settings.Diagnostics)
        {
            app.Logger.LogWarning("{GitHubAppConfiguration}", diagnostic);
        }

        var routes = app.MapGroup(RoutePrefix).RequireAuthorization(OwnerIdentity.Policy);
        routes.MapPost("/connect", async (HttpContext context, IAntiforgery antiforgery, TimeProvider time) =>
        {
            if (settings.Registration is not { } registration)
            {
                return Results.NotFound();
            }
            if (!registration.MatchesOrigin(context.Request) || !await antiforgery.IsRequestValidAsync(context))
            {
                return Results.BadRequest();
            }
            if (OwnerIdentity.GetOwnerId(context.User) is not Guid ownerId || OwnerSessions.GetSessionId(context.User) is not { } sessionId)
            {
                return Results.Forbid();
            }

            var properties = new AuthenticationProperties { RedirectUri = AccountsUrl("github-failed"), IssuedUtc = time.GetUtcNow() };
            properties.Items.Add(ConnectedAccountOAuth.OwnerKey, ownerId.ToString("N"));
            properties.Items.Add(ConnectedAccountOAuth.SessionKey, sessionId);
            ConnectedAccountOAuth.SetResponseHeaders(context);
            return Results.Challenge(properties, [GitHubAppRegistration.Scheme]);
        });
        routes.MapPost("/disconnect", async (HttpContext context, IAntiforgery antiforgery, IGitHubAuthorizationStore store) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context))
            {
                return Results.BadRequest();
            }

            var ownerId = OwnerIdentity.GetOwnerId(context.User)!.Value;
            return await store.RemoveAsync(ownerId, context.RequestAborted)
                ? Results.LocalRedirect(AccountsUrl("github-removed"))
                : Results.NotFound();
        });
    }

    internal static string AccountsUrl(string outcome) => $"/?accounts={outcome}";

    private static void ReturnToAccounts(HttpContext context, string outcome) => context.Response.Redirect(AccountsUrl(outcome));

    /// <summary>GitHub logins: 1-39 letters, digits or single hyphens, not starting with a hyphen.</summary>
    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})$", RegexOptions.CultureInvariant)]
    internal static partial Regex Login();
}

internal sealed class GitHubAuthorizationOAuthHandler(
    IOptionsMonitor<OAuthOptions> options, ILoggerFactory logger, UrlEncoder encoder,
    GitHubAppRegistration app, IGitHubAuthorizationStore store, OwnerSessions sessions)
    : OAuthHandler<OAuthOptions>(options, logger, encoder)
{
    protected override async Task<HandleRequestResult> HandleRemoteAuthenticateAsync()
    {
        ConnectedAccountOAuth.SetResponseHeaders(Context);
        if (!HttpMethods.IsGet(Request.Method) || !app.MatchesOrigin(Request)
            || Request.Path.Value != GitHubAppRegistration.CallbackPath || Request.Query["state"].Count != 1
            || Request.Query["code"].Count != 1 || Request.Query.ContainsKey("error"))
        {
            return Reject("invalid callback or authorization declined");
        }

        var properties = Options.StateDataFormat.Unprotect(Request.Query["state"].ToString());
        var now = TimeProvider.GetUtcNow();
        if (properties?.IssuedUtc is not { } issued || issued > now || issued + ConnectedAccountOAuth.FlowLifetime <= now
            || properties.GetString(ConnectedAccountOAuth.SessionKey) is not { } sessionId)
        {
            return Reject("invalid or expired state");
        }

        // Request handlers run before the default cookie middleware populates HttpContext.User.
        var signIn = await Context.AuthenticateAsync(OidcSignIn.CookieScheme);
        if (signIn.Principal is not { } actor || !sessions.IsActive(sessionId) || OwnerSessions.GetSessionId(actor) != sessionId
            || OwnerIdentity.GetOwnerId(actor)?.ToString("N") != properties.GetString(ConnectedAccountOAuth.OwnerKey))
        {
            return Reject("owner session changed");
        }

        try
        {
            // The framework validates its correlation cookie before it calls ExchangeCodeAsync.
            var result = await base.HandleRemoteAuthenticateAsync();
            return result.Succeeded ? result : Reject("correlation, token exchange or account verification failed");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or FormatException or AuthenticationFailureException
            || ex is OperationCanceledException && !Context.RequestAborted.IsCancellationRequested)
        {
            return Reject("GitHub request failed");
        }
        catch (Exception ex) when (TransientDatabaseFailure.IsTransient(ex) || PersistenceAccessException.IsWriteConflict(ex))
        {
            return Reject("authorization store temporarily unavailable");
        }
    }

    protected override Task<OAuthTokenResponse> ExchangeCodeAsync(OAuthCodeExchangeContext context) =>
        context.RedirectUri == app.CallbackUrl
            ? base.ExchangeCodeAsync(context)
            : Task.FromResult(OAuthTokenResponse.Failed(new InvalidOperationException("Incorrect callback URL.")));

    protected override async Task<AuthenticationTicket> CreateTicketAsync(
        ClaimsIdentity identity, AuthenticationProperties properties, OAuthTokenResponse response)
    {
        // Only expiring GitHub App user tokens with a refresh token are accepted, so access can be renewed and revoked.
        var tokens = response.Response is { } json ? GitHubTokenResponse.Parse(json.RootElement, app.ClientId, TimeProvider.GetUtcNow()) : null;
        if (tokens is null)
        {
            throw new AuthenticationFailureException(
                "GitHub did not return an expiring user token. Enable user-to-server token expiration for the GitHub App.");
        }

        var ct = Context.RequestAborted;
        var account = await GetAccountAsync(tokens.AccessToken, ct);
        var ownerId = Guid.ParseExact(properties.GetString(ConnectedAccountOAuth.OwnerKey)!, "N");
        if (account is null || !sessions.IsActive(properties.GetString(ConnectedAccountOAuth.SessionKey)!))
        {
            throw new AuthenticationFailureException("The GitHub account or owner session is no longer valid.");
        }

        var outcome = await store.SaveAsync(ownerId, account, tokens, ct);
        properties.Items[ConnectedAccountOAuth.OutcomeKey] = $"github-{outcome}";
        return new AuthenticationTicket(new ClaimsPrincipal(identity), properties, Scheme.Name);
    }

    private async Task<GitHubAccount?> GetAccountAsync(string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, GitHubAppRegistration.UserEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("TaylorOS", "1.0"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        using var response = await Backchannel.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var root = json.RootElement;
        return root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var userId) && userId > 0
            && root.TryGetProperty("login", out var login) && login.ValueKind == JsonValueKind.String
            && login.GetString() is { } name && GitHubAuthorizationOAuth.Login().IsMatch(name)
                ? new GitHubAccount(userId, name)
                : null;
    }

    private HandleRequestResult Reject(string reason)
    {
        Logger.LogWarning("GitHub authorization for Copilot did not complete: {Reason}.", reason);
        return HandleRequestResult.Fail("Could not verify the GitHub authorization request.");
    }
}
