using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;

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
    internal const string MailOnlyKey = "mail-only";
    internal static readonly TimeSpan FlowLifetime = TimeSpan.FromMinutes(10);

    extension(IHostApplicationBuilder builder)
    {
        /// <summary>
        /// Enables the OAuth connect flow for each configured account provider and removes the providers that aren't
        /// configured. Providers can be registered before or after this call; <paramref name="read"/> defaults to the
        /// environment. Later calls do nothing.
        /// </summary>
        public IHostApplicationBuilder AddConnectedAccounts(Func<string, string?>? read = null)
        {
            var services = builder.Services;
            if (services.Any(d => d.ServiceType == typeof(ConnectedAccountSettings)))
            {
                return builder;
            }

            // Scheme registration and the settings singleton must see the same values, so each setting is read once.
            var source = read ?? Environment.GetEnvironmentVariable;
            var values = new ConcurrentDictionary<string, string?>(StringComparer.Ordinal);
            read = name => values.GetOrAdd(name, source);
            services.AddSingleton(sp => new ConnectedAccountSettings(sp.GetServices<AccountProviderDefinition>(), read));
            services.AddOptions<ConnectedAccountScopeOptions>();
            services.TryAddSingleton<ConnectedAccountScopes>();
            services.TryAddScoped<ConnectedAccountStore>();
            services.TryAddScoped<IConnectedAccountStore>(services => services.GetRequiredService<ConnectedAccountStore>());
            var auth = services.AddAuthentication();
            builder.TayOs
                .ConfigureProviderHttpClients(client => ProviderHttpPolicy.ConfigureReadClient(services.AddHttpClient(client.Name)))
                .ConfigureAccountProviders(provider =>
                {
                    if (new ConnectedAccountSettings([provider], read).Find(provider.Kind.Id) is { } registration)
                    {
                        AddConnectFlow(auth, registration);
                    }
                    else
                    {
                        services.RemoveAllKeyed<IAccountProvider>(provider.Kind.Id);
                    }
                });
            return builder;
        }
    }

    private static void AddConnectFlow(AuthenticationBuilder auth, ConnectedAccountRegistration registration)
    {
        var provider = registration.Provider;
        auth.AddOAuth<OAuthOptions, ConnectedAccountOAuthHandler>(registration.Scheme, options =>
        {
            options.ClientId = provider.ClientId;
            options.ClientSecret = provider.ClientSecret;
            options.CallbackPath = registration.CallbackPath;
            options.AuthorizationEndpoint = provider.AuthorizationEndpoint;
            options.TokenEndpoint = provider.TokenEndpoint;
            options.UserInformationEndpoint = provider.UserInfoEndpoint;
            options.BackchannelHttpHandler = new HttpClientHandler { AllowAutoRedirect = false };
            options.BackchannelTimeout = TimeSpan.FromSeconds(15);
            options.SignInScheme = OidcSignIn.CookieScheme;
            options.UsePkce = true;
            options.SaveTokens = false;
            options.RemoteAuthenticationTimeout = FlowLifetime;
            options.CorrelationCookie.Name = "__Secure-TaylorOs-account-";
            options.CorrelationCookie.SecurePolicy = CookieSecurePolicy.Always;
            options.CorrelationCookie.SameSite = SameSiteMode.Lax;
            foreach (var scope in provider.SignInScopes)
            {
                options.Scope.Add(scope);
            }
            foreach (var (name, value) in provider.AuthorizationParameters)
            {
                options.AdditionalAuthorizationParameters[name] = value;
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

    extension(WebApplication app)
    {
        public void MapConnectedAccounts()
        {
            var settings = app.Services.GetRequiredService<ConnectedAccountSettings>();
            foreach (var diagnostic in settings.Diagnostics)
            {
                app.Logger.LogWarning("{ConnectedAccountConfiguration}", diagnostic);
            }

            var routes = app.MapGroup(RoutePrefix).RequireAuthorization(OwnerIdentity.Policy);
            routes.MapPost("/{provider}/connect", (string provider, HttpContext context, IAntiforgery antiforgery,
                IConnectedAccountStore store, ConnectedAccountScopes scopes, TimeProvider time) => BeginAsync(provider, null, false, false, context, antiforgery, store, settings, scopes, time));
            routes.MapPost("/{provider}/reconnect/{id:guid}", (string provider, Guid id, HttpContext context, IAntiforgery antiforgery,
                IConnectedAccountStore store, ConnectedAccountScopes scopes, TimeProvider time) => BeginAsync(provider, id, false, false, context, antiforgery, store, settings, scopes, time));
            // The only way to grant the extra scope for confirmed cleanup: an explicit, per-connection reconnect.
            routes.MapPost("/{provider}/enable-cleanup/{id:guid}", (string provider, Guid id, HttpContext context, IAntiforgery antiforgery,
                IConnectedAccountStore store, ConnectedAccountScopes scopes, TimeProvider time) => BeginAsync(provider, id, true, false, context, antiforgery, store, settings, scopes, time));
            // A declined combined consent returns no grant at all, so owners who can't grant calendar access still connect mail.
            routes.MapPost("/{provider}/connect-mail", (string provider, HttpContext context, IAntiforgery antiforgery,
                IConnectedAccountStore store, ConnectedAccountScopes scopes, TimeProvider time) => BeginAsync(provider, null, false, true, context, antiforgery, store, settings, scopes, time));
            routes.MapPost("/{provider}/reconnect-mail/{id:guid}", (string provider, Guid id, HttpContext context, IAntiforgery antiforgery,
                IConnectedAccountStore store, ConnectedAccountScopes scopes, TimeProvider time) => BeginAsync(provider, id, false, true, context, antiforgery, store, settings, scopes, time));
            routes.MapPost("/remove/{id:guid}", async (Guid id, HttpContext context, IAntiforgery antiforgery, IConnectedAccountStore store) =>
            {
                if (!await antiforgery.IsRequestValidAsync(context))
                {
                    return Results.BadRequest();
                }

                var removed = await store.RemoveAsync(id.ToString("N"), context.RequestAborted);
                return removed is null ? Results.NotFound() : Results.LocalRedirect(AccountsUrl($"removed-{removed}"));
            });
        }
    }

    private static async Task<IResult> BeginAsync(string provider, Guid? id, bool cleanup, bool mailOnly, HttpContext context, IAntiforgery antiforgery,
        IConnectedAccountStore store, ConnectedAccountSettings settings, ConnectedAccountScopes scopes, TimeProvider time)
    {
        var registration = settings.Find(provider);
        if (registration is null || (cleanup && scopes.Cleanup(provider).Length == 0) || (mailOnly && !scopes.HasOptional(provider)))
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

        // Every connect and reconnect asks for the scopes of all registered features together, so one consent enables them.
        var properties = new OAuthChallengeProperties
        {
            RedirectUri = AccountsUrl("failed"), IssuedUtc = time.GetUtcNow(), Scope = Requested(scopes, registration, mailOnly)
        };
        if (cleanup)
        {
            properties.Items.Add(CleanupKey, "true");
            properties.Scope = [.. scopes.Requested(registration), .. scopes.Cleanup(provider)];
        }
        if (mailOnly)
        {
            properties.Items.Add(MailOnlyKey, "true");
        }
        properties.Items.Add(OwnerKey, ownerId.ToString("N"));
        properties.Items.Add(SessionKey, sessionId);
        if (id is Guid connectionId)
        {
            var target = await store.GetReconnectTargetAsync(provider, connectionId.ToString("N"), context.RequestAborted);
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

    internal static string[] Requested(ConnectedAccountScopes scopes, ConnectedAccountRegistration registration, bool mailOnly) =>
        mailOnly ? scopes.RequiredOnly(registration) : scopes.Requested(registration);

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
    ConnectedAccountSettings settings, ConnectedAccountScopes scopes, IServiceScopeFactory serviceScopes, OwnerSessions sessions)
    : OAuthHandler<OAuthOptions>(options, logger, encoder)
{
    // The verified owner of this callback. Remote handlers run before the request's user scope is bound.
    private TayOsUser? _user;

    private ConnectedAccountRegistration Registration => settings.Enabled.Single(p => p.Scheme == Scheme.Name);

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
            || OwnerSessions.GetSessionId(actor) != sessionId || OwnerIdentity.GetTayOsUser(actor) is not { } user
            || user.Id.ToString("N") != properties.GetString(ConnectedAccountOAuth.OwnerKey))
        {
            return Reject("owner session changed");
        }
        _user = user;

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
        catch (AccountProviderException ex)
        {
            return Reject($"provider reported {ex.Failure}");
        }
        catch (Exception ex) when (TransientDatabaseFailure.IsTransient(ex) || PersistenceAccessException.IsWriteConflict(ex))
        {
            return Reject("account store temporarily unavailable");
        }
    }

    /// <summary>The standard OAuth 2.0 code exchange with PKCE, for every provider.</summary>
    protected override async Task<OAuthTokenResponse> ExchangeCodeAsync(OAuthCodeExchangeContext context)
    {
        if (context.RedirectUri != Registration.CallbackUrl)
        {
            return OAuthTokenResponse.Failed(new InvalidOperationException("Incorrect callback URL."));
        }
        if (!context.Properties.Items.Remove(OAuthConstants.CodeVerifierKey, out var verifier) || string.IsNullOrEmpty(verifier))
        {
            return CodeExchangeRejected();
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, Options.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["client_id"] = Options.ClientId,
                ["client_secret"] = Options.ClientSecret,
                ["redirect_uri"] = context.RedirectUri,
                ["code"] = context.Code,
                [OAuthConstants.CodeVerifierKey] = verifier
            })
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await Backchannel.SendAsync(request, Context.RequestAborted);
        ProviderResponses.ThrowIfUnavailable(response);
        if (!response.IsSuccessStatusCode)
        {
            return CodeExchangeRejected();
        }

        using var body = await response.Content.ReadAsStreamAsync(Context.RequestAborted);
        var json = await JsonDocument.ParseAsync(body, cancellationToken: Context.RequestAborted);
        if (json.RootElement.ValueKind != JsonValueKind.Object || json.RootElement.TryGetProperty("error", out _))
        {
            json.Dispose();
            return CodeExchangeRejected();
        }
        return OAuthTokenResponse.Success(json);
    }

    /// <summary>Reads the signed-in account with OpenID Connect user info. Null when it has no usable stable subject.</summary>
    private async Task<ProviderAccount?> GetUserInfoAsync(string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Options.UserInformationEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await Backchannel.SendAsync(request, ct);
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

    private static string? DisplayText(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 256 && !value.Any(char.IsControl) ? value.Trim() : null;

    private static OAuthTokenResponse CodeExchangeRejected() =>
        OAuthTokenResponse.Failed(new InvalidOperationException("The provider rejected the code exchange."));

    protected override async Task<AuthenticationTicket> CreateTicketAsync(
        ClaimsIdentity identity, AuthenticationProperties properties, OAuthTokenResponse response)
    {
        var registration = Registration;
        var access = response.AccessToken;
        var refresh = response.RefreshToken;
        if (string.IsNullOrWhiteSpace(access) || access.Any(c => c is <= ' ' or > '~')
            || string.IsNullOrWhiteSpace(refresh) || !string.Equals(response.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase)
            || !int.TryParse(response.ExpiresIn, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds <= 0
            || response.Response is not { } json || !scopes.HasRequiredScopes(json.RootElement, registration,
                properties.Items.ContainsKey(ConnectedAccountOAuth.CleanupKey)))
        {
            throw new AuthenticationFailureException("The provider did not return the required delegated grant.");
        }

        var ct = Context.RequestAborted;
        var user = _user ?? throw new AuthenticationFailureException("The owner session was not verified.");
        var profile = await GetUserInfoAsync(access, ct);
        if (profile is null || !sessions.IsActive(properties.GetString(ConnectedAccountOAuth.SessionKey)!))
        {
            throw new AuthenticationFailureException("The delegated account or owner session is no longer valid.");
        }

        var target = properties.GetString(ConnectedAccountOAuth.ConnectionKey) is { } id
            ? new ReconnectTarget(id, Guid.ParseExact(properties.GetString(ConnectedAccountOAuth.RevisionKey)!, "N")) : null;
        var tokens = new DelegatedTokens(access, refresh, TimeProvider.GetUtcNow().AddSeconds(seconds), registration.Provider.ClientId);
        // Only the explicit enable-cleanup flow turns cleanup on, and only when the provider granted its scope.
        var cleanup = properties.Items.ContainsKey(ConnectedAccountOAuth.CleanupKey);
        await using var scope = await serviceScopes.CreateUserScopeAsync(user);
        var store = scope.ServiceProvider.GetRequiredService<IConnectedAccountStore>();
        var (outcome, revision) = await store.SaveGrantAsync(registration.ProviderId, target, profile, tokens, ct,
            scopes.GetCapabilities(json.RootElement, registration.ProviderId, ConnectedAccountOAuth.Requested(scopes, registration,
                properties.Items.ContainsKey(ConnectedAccountOAuth.MailOnlyKey))));
        // A reconnect turns cleanup off; the enable-cleanup flow then turns it on, but only while the grant it validated
        // is still current.
        if (cleanup && outcome == "reconnected"
            && scope.ServiceProvider.GetService<IMailSettings>() is { } mail
            && await mail.SetCleanupEnabledAsync(target!.Id, true, revision, ct))
        {
            outcome = "cleanup-enabled";
        }
        properties.Items[ConnectedAccountOAuth.OutcomeKey] = outcome;
        return new AuthenticationTicket(new ClaimsPrincipal(identity), properties, Scheme.Name);
    }

    private HandleRequestResult Reject(string reason)
    {
        Logger.LogWarning("Connected-account OAuth for {Provider} did not complete: {Reason}.", Registration.ProviderId, reason);
        return HandleRequestResult.Fail("Could not verify the connected-account request.");
    }
}
