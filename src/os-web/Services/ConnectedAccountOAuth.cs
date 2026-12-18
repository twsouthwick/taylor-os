using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TayOs.Data;

namespace TayOs.Services;

internal static class ConnectedAccountOAuth
{
    internal const string RoutePrefix = "/auth/accounts";
    internal const string OwnerKey = "owner";
    internal const string SessionKey = "session";
    internal const string ConnectionKey = "connection";
    internal const string RevisionKey = "revision";
    internal const string OutcomeKey = "outcome";
    internal const string CleanupKey = "cleanup";
    internal static readonly TimeSpan FlowLifetime = TimeSpan.FromMinutes(10);

    public static void AddConnectedAccounts(this WebApplicationBuilder builder) =>
        AddConnectedAccounts(builder.Services, new ConnectedAccountSettings(Environment.GetEnvironmentVariable));

    internal static void AddConnectedAccounts(IServiceCollection services, ConnectedAccountSettings settings)
    {
        services.AddSingleton(settings);
        services.TryAddSingleton<ConnectedAccountStore>();
        services.TryAddSingleton<IConnectedAccountStore>(services => services.GetRequiredService<ConnectedAccountStore>());
        var auth = services.AddAuthentication();
        foreach (var registration in settings.Enabled)
        {
            services.TryAddKeyedSingleton<IEmailProvider, OAuthEmailProvider>(registration.Provider);
            auth.AddOAuth<OAuthOptions, ConnectedAccountOAuthHandler>(registration.Scheme, options =>
            {
                options.ClientId = registration.ClientId;
                options.ClientSecret = registration.ClientSecret;
                options.CallbackPath = registration.CallbackPath;
                options.AuthorizationEndpoint = registration.AuthorizationEndpoint;
                options.TokenEndpoint = registration.TokenEndpoint;
                options.UserInformationEndpoint = registration.UserInfoEndpoint;
                options.BackchannelHttpHandler = new HttpClientHandler { AllowAutoRedirect = false };
                options.BackchannelTimeout = TimeSpan.FromSeconds(15);
                options.SignInScheme = OidcSignIn.CookieScheme;
                options.UsePkce = true;
                options.SaveTokens = false;
                options.RemoteAuthenticationTimeout = FlowLifetime;
                options.CorrelationCookie.Name = "__Secure-TaylorOs-account-";
                options.CorrelationCookie.SecurePolicy = CookieSecurePolicy.Always;
                options.CorrelationCookie.SameSite = SameSiteMode.Lax;
                foreach (var scope in registration.Scopes)
                {
                    options.Scope.Add(scope);
                }
                options.AdditionalAuthorizationParameters["prompt"] = "select_account";
                if (registration.Provider == ConnectedAccountSettings.Google)
                {
                    options.AdditionalAuthorizationParameters["access_type"] = "offline";
                    options.AdditionalAuthorizationParameters["prompt"] = "consent select_account";
                }

                options.Events.OnTicketReceived = context =>
                {
                    // This is a delegation, not a sign-in. Never replace or attach tokens to the app session.
                    context.HandleResponse();
                    ReturnToAccounts(context.HttpContext, context.Properties?.Items[OutcomeKey] ?? "failed");
                    return Task.CompletedTask;
                };
                options.Events.OnRemoteFailure = context =>
                {
                    context.HandleResponse();
                    ReturnToAccounts(context.HttpContext, "failed");
                    return Task.CompletedTask;
                };
            });
        }
    }

    public static void MapConnectedAccounts(this WebApplication app)
    {
        var settings = app.Services.GetRequiredService<ConnectedAccountSettings>();
        foreach (var diagnostic in settings.Diagnostics)
        {
            app.Logger.LogWarning("{ConnectedAccountConfiguration}", diagnostic);
        }

        var routes = app.MapGroup(RoutePrefix).RequireAuthorization(OwnerIdentity.Policy);
        routes.MapPost("/{provider}/connect", (string provider, HttpContext context, IAntiforgery antiforgery,
            IConnectedAccountStore store, TimeProvider time) => BeginAsync(provider, null, false, context, antiforgery, store, settings, time));
        routes.MapPost("/{provider}/reconnect/{id:guid}", (string provider, Guid id, HttpContext context, IAntiforgery antiforgery,
            IConnectedAccountStore store, TimeProvider time) => BeginAsync(provider, id, false, context, antiforgery, store, settings, time));
        // The only way to grant the extra scope for confirmed cleanup: an explicit, per-connection reconnect.
        routes.MapPost("/{provider}/enable-cleanup/{id:guid}", (string provider, Guid id, HttpContext context, IAntiforgery antiforgery,
            IConnectedAccountStore store, TimeProvider time) => BeginAsync(provider, id, true, context, antiforgery, store, settings, time));
        routes.MapPost("/remove/{id:guid}", async (Guid id, HttpContext context, IAntiforgery antiforgery, IConnectedAccountStore store) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context))
            {
                return Results.BadRequest();
            }

            var ownerId = OwnerIdentity.GetOwnerId(context.User)!.Value;
            var removed = await store.RemoveAsync(ownerId, id.ToString("N"), context.RequestAborted);
            return removed is null ? Results.NotFound() : Results.LocalRedirect(AccountsUrl($"removed-{removed}"));
        });
    }

    private static async Task<IResult> BeginAsync(string provider, Guid? id, bool cleanup, HttpContext context, IAntiforgery antiforgery,
        IConnectedAccountStore store, ConnectedAccountSettings settings, TimeProvider time)
    {
        var registration = settings.Find(provider);
        if (registration is null || (cleanup && registration.CleanupScopeList.Length == 0))
        {
            return Results.NotFound();
        }
        if (!registration.MatchesOrigin(context.Request) || !await antiforgery.IsRequestValidAsync(context))
        {
            return Results.BadRequest();
        }

        if (OwnerIdentity.GetOwnerId(context.User) is not Guid ownerId ||
            OwnerSessions.GetSessionId(context.User) is not { } sessionId)
        {
            return Results.Forbid();
        }

        var properties = new OAuthChallengeProperties { RedirectUri = AccountsUrl("failed"), IssuedUtc = time.GetUtcNow() };
        if (cleanup)
        {
            properties.Items.Add(CleanupKey, "true");
            properties.Scope = [.. registration.Scopes, .. registration.CleanupScopeList];
        }
        properties.Items.Add(OwnerKey, ownerId.ToString("N"));
        properties.Items.Add(SessionKey, sessionId);
        if (id is Guid connectionId)
        {
            var target = await store.GetReconnectTargetAsync(ownerId, provider, connectionId.ToString("N"), context.RequestAborted);
            if (target is null)
            {
                return Results.NotFound();
            }
            properties.Items.Add(ConnectionKey, target.Id);
            properties.Items.Add(RevisionKey, target.Revision.ToString("N"));
        }

        SetResponseHeaders(context);
        return Results.Challenge(properties, [registration.Scheme]);
    }

    private static string AccountsUrl(string outcome) => $"/?accounts={outcome}";

    private static void ReturnToAccounts(HttpContext context, string outcome) =>
        context.Response.Redirect(AccountsUrl(outcome));

    internal static void SetResponseHeaders(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
    }
}

internal sealed class ConnectedAccountOAuthHandler(
    IOptionsMonitor<OAuthOptions> options, ILoggerFactory logger, UrlEncoder encoder,
    ConnectedAccountSettings settings, IConnectedAccountStore store, OwnerSessions sessions)
    : OAuthHandler<OAuthOptions>(options, logger, encoder)
{
    private ConnectedAccountRegistration Registration => settings.Enabled.Single(p => p.Scheme == Scheme.Name);
    private IEmailProvider Provider => Context.RequestServices.GetRequiredKeyedService<IEmailProvider>(Registration.Provider);

    protected override async Task<HandleRequestResult> HandleRemoteAuthenticateAsync()
    {
        ConnectedAccountOAuth.SetResponseHeaders(Context);
        if (!HttpMethods.IsGet(Request.Method) || !Registration.MatchesOrigin(Request)
            || Request.Path.Value != Registration.CallbackPath || Request.Query["state"].Count != 1
            || Request.Query["code"].Count != 1 || Request.Query.ContainsKey("error"))
        {
            return Reject("invalid callback or consent declined");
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
        if (signIn.Principal is not { } actor || !sessions.IsActive(sessionId)
            || OwnerSessions.GetSessionId(actor) != sessionId || OwnerIdentity.GetOwnerId(actor)?.ToString("N") != properties.GetString(ConnectedAccountOAuth.OwnerKey))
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
            return Reject("provider request failed");
        }
        catch (EmailProviderException ex)
        {
            return Reject($"provider reported {ex.Failure}");
        }
        catch (Exception ex) when (TransientDatabaseFailure.IsTransient(ex) || PersistenceAccessException.IsWriteConflict(ex))
        {
            return Reject("account store temporarily unavailable");
        }
    }

    protected override Task<OAuthTokenResponse> ExchangeCodeAsync(OAuthCodeExchangeContext context) =>
        context.RedirectUri == Registration.CallbackUrl
            ? Provider.ExchangeAsync(GetOwnerId(context.Properties), Backchannel, Options, context, Context.RequestAborted)
            : Task.FromResult(OAuthTokenResponse.Failed(new InvalidOperationException("Incorrect callback URL.")));

    protected override async Task<AuthenticationTicket> CreateTicketAsync(
        ClaimsIdentity identity, AuthenticationProperties properties, OAuthTokenResponse response)
    {
        var registration = Registration;
        var access = response.AccessToken;
        var refresh = response.RefreshToken;
        if (string.IsNullOrWhiteSpace(access) || access.Any(c => c is <= ' ' or > '~')
            || string.IsNullOrWhiteSpace(refresh) || !string.Equals(response.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase)
            || !int.TryParse(response.ExpiresIn, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds <= 0
            || response.Response is not { } json || !HasRequiredScopes(json.RootElement, registration,
                properties.Items.ContainsKey(ConnectedAccountOAuth.CleanupKey)))
        {
            throw new AuthenticationFailureException("The provider did not return the required delegated grant.");
        }

        var ct = Context.RequestAborted;
        var ownerId = GetOwnerId(properties);
        var profile = await Provider.GetAccountAsync(ownerId, Backchannel, Options.UserInformationEndpoint, access, ct);
        if (profile is null || !sessions.IsActive(properties.GetString(ConnectedAccountOAuth.SessionKey)!))
        {
            throw new AuthenticationFailureException("The delegated account or owner session is no longer valid.");
        }

        var target = properties.GetString(ConnectedAccountOAuth.ConnectionKey) is { } id
            ? new ReconnectTarget(id, Guid.ParseExact(properties.GetString(ConnectedAccountOAuth.RevisionKey)!, "N")) : null;
        var tokens = new DelegatedTokens(access, refresh, TimeProvider.GetUtcNow().AddSeconds(seconds), registration.ClientId);
        // Only the explicit enable-cleanup flow turns cleanup on, and only when the provider granted its scope.
        var cleanup = properties.Items.ContainsKey(ConnectedAccountOAuth.CleanupKey);
        var outcome = await store.SaveAsync(ownerId, registration.Provider, target, profile, tokens, ct, cleanup,
            GetCapabilities(json.RootElement, registration));
        if (cleanup && outcome == "reconnected")
        {
            outcome = "cleanup-enabled";
        }
        properties.Items[ConnectedAccountOAuth.OutcomeKey] = outcome;
        return new AuthenticationTicket(new ClaimsPrincipal(identity), properties, Scheme.Name);
    }

    private HandleRequestResult Reject(string reason)
    {
        Logger.LogWarning("Connected-account OAuth for {Provider} did not complete: {Reason}.", Registration.Provider, reason);
        return HandleRequestResult.Fail("Could not verify the connected-account request.");
    }

    private static Guid GetOwnerId(AuthenticationProperties properties) =>
        Guid.ParseExact(properties.GetString(ConnectedAccountOAuth.OwnerKey)!, "N");

    internal static bool HasRequiredScopes(JsonElement response, ConnectedAccountRegistration registration, bool cleanup)
    {
        string[] required = cleanup ? [.. registration.RequiredScopes, .. registration.CleanupScopeList] : registration.RequiredScopes;
        if (!response.TryGetProperty("scope", out _))
        {
            // OAuth allows omitting scope only when it matches the request, but the cleanup upgrade must show its write scope.
            return !cleanup;
        }
        return Grants(response, registration, required);
    }

    /// <summary>
    /// What the grant lets Taylor OS read. Mail is required by <see cref="HasRequiredScopes"/>; calendar is added only
    /// when the provider granted every calendar scope, so a partial consent still connects mail.
    /// </summary>
    internal static ConnectedAccountCapabilities GetCapabilities(JsonElement response, ConnectedAccountRegistration registration) =>
        ConnectedAccountCapabilities.Mail
        | (registration.CalendarScopeList.Length > 0
            // An omitted scope means the request was granted as asked.
            && (!response.TryGetProperty("scope", out _) || Grants(response, registration, registration.CalendarScopeList))
            ? ConnectedAccountCapabilities.Calendar : ConnectedAccountCapabilities.None);

    private static bool Grants(JsonElement response, ConnectedAccountRegistration registration, string[] required)
    {
        if (!response.TryGetProperty("scope", out var value) || value.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        var granted = value.GetString()!.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return required.All(scope => granted.Contains(scope, StringComparer.Ordinal)
            || (registration.Provider == ConnectedAccountSettings.Graph
                && granted.Contains($"https://graph.microsoft.com/{scope}", StringComparer.Ordinal)));
    }
}
