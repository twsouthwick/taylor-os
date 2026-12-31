using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TayOs.Components.Panes;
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
    internal const string AccessKey = "access";
    private const string SetupKey = "setup";
    private const string IntentKey = "intent";
    private const string ReturnToKey = "returnTo";
    internal static readonly TimeSpan FlowLifetime = TimeSpan.FromMinutes(10);

    extension(IHostApplicationBuilder builder)
    {
        /// <summary>
        /// Enables the OAuth connect flow for each configured account provider and removes the providers that aren't
        /// configured, using the settings in <see cref="IHostApplicationBuilder.Configuration"/>. Providers can be registered
        /// before or after this call. Later calls do nothing.
        /// </summary>
        public IHostApplicationBuilder AddConnectedAccounts()
        {
            var services = builder.Services;
            if (services.Any(d => d.ServiceType == typeof(ConnectedAccountSettings)))
            {
                return builder;
            }

            // Scheme registration and the settings singleton must see the same values, so each setting is read once.
            var configuration = builder.Configuration;
            var values = new ConcurrentDictionary<string, string?>(StringComparer.Ordinal);
            Func<string, string?> read = name => values.GetOrAdd(name, key => configuration[key]);
            services.AddSingleton(sp => new ConnectedAccountSettings(sp.GetServices<AccountProviderDefinition>(), read,
                sp.GetServices<IntegrationProvider>()));
            services.AddOptions<ConnectedAccountScopeOptions>();
            services.TryAddSingleton<ConnectedAccountScopes>();
            var auth = services.AddAuthentication();
            builder.TayOs
                .ConfigureProviderHttpClients(client => ProviderHttpPolicy.ConfigureReadClient(services.AddHttpClient(client.Name)))
                .ConfigureAccountProviders(provider =>
                {
                    if (provider.CredentialFields is not null)
                        return;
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
            options.UserInformationEndpoint = provider.Profile is { } profile
                ? profile.Endpoint?.AbsoluteUri ?? string.Empty : provider.UserInfoEndpoint;
            options.BackchannelHttpHandler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = provider.Profile is null };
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
                ReturnToAccounts(context.HttpContext, context.Properties?.GetString(OutcomeKey) ?? "failed", context.Properties);
                return Task.CompletedTask;
            };
            options.Events.OnRemoteFailure = context =>
            {
                context.HandleResponse();
                ReturnToAccounts(context.HttpContext, context.Properties?.GetString(OutcomeKey) ?? "failed", context.Properties);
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
                ConnectedAccountScopes scopes, TimeProvider time) => BeginAsync(provider, null, context, antiforgery, settings, scopes, time));
            routes.MapPost("/{provider}/reconnect/{id:guid}", (string provider, Guid id, HttpContext context, IAntiforgery antiforgery,
                ConnectedAccountScopes scopes, TimeProvider time) => BeginAsync(provider, id, context, antiforgery, settings, scopes, time));
            if (settings.CredentialProviders.Count != 0)
                CredentialAccountEndpoints.Map(routes);
            routes.MapPost("/remove/{id:guid}", async (Guid id, HttpContext context, IAntiforgery antiforgery,
                IEnumerable<AccountProviderDefinition> providers) =>
            {
                if (!await antiforgery.IsRequestValidAsync(context))
                {
                    return Results.BadRequest();
                }

                var connections = new AccountConnections(context.GetTayOsUser(), providers);
                var removed = await connections.RemoveAsync(id.ToString("N"), context.RequestAborted);
                if (removed is not null && settings.CredentialProviders.Any(provider => provider.Kind.Id == removed))
                    return Results.LocalRedirect(AccountsUrl(context, "removed-credential"));
                return removed is null ? Results.NotFound() : Results.LocalRedirect(AccountsUrl(context, $"removed-{removed}"));
            });
        }
    }

    private static async Task<IResult> BeginAsync(string provider, Guid? id, HttpContext context, IAntiforgery antiforgery,
        ConnectedAccountSettings settings, ConnectedAccountScopes scopes, TimeProvider time)
    {
        var registration = settings.Find(provider);
        if (registration is null)
        {
            return Results.NotFound();
        }
        if (!registration.MatchesOrigin(context.Request) || !await antiforgery.IsRequestValidAsync(context))
        {
            return Results.BadRequest();
        }

        if (OwnerSessions.GetSessionId(context.User) is not { } sessionId)
        {
            return Results.Forbid();
        }

        if (!context.Request.HasFormContentType)
        {
            return Results.BadRequest();
        }
        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (!TryReadSelection(provider, context, form, scopes, out var setup, out var selected))
        {
            return Results.BadRequest();
        }

        var user = context.GetTayOsUser();
        var properties = new OAuthChallengeProperties
        {
            RedirectUri = AccountsUrl(context, "failed"), IssuedUtc = time.GetUtcNow(), Scope = scopes.Requested(registration.Provider, selected)
        };
        SetSetup(properties, setup);
        properties.Items.Add(AccessKey, string.Join(',', selected.Ids));
        properties.Items.Add(OwnerKey, user.Id.ToString("N"));
        properties.Items.Add(SessionKey, sessionId);
        if (id is Guid connectionId)
        {
            var target = await user.AccountStore(provider).GetReconnectTargetAsync(connectionId.ToString("N"), context.RequestAborted);
            if (target is null)
            {
                return Results.NotFound();
            }
            properties.Items.Add(ConnectionKey, target.Id);
            properties.Items.Add(RevisionKey, target.Revision.ToString("N"));
        }
        if (selected == ConnectedAccountAccess.None)
        {
            return Results.LocalRedirect(AccountsUrl(context, "select-access", properties));
        }

        if (!await user.Providers.IsEnabledAsync(provider, context.RequestAborted))
            return Results.LocalRedirect(AccountsUrl(context, "provider-disabled", properties));

        SetResponseHeaders(context);
        return Results.Challenge(properties, [registration.Scheme]);
    }

    internal static bool TryReadSelection(string provider, HttpContext context, IFormCollection form, ConnectedAccountScopes scopes,
        out AccountSetupContext? setup, out ConnectedAccountAccess selected)
    {
        setup = null;
        selected = ConnectedAccountAccess.None;
        if (form.TryGetValue(SetupKey, out var setupField))
        {
            if (setupField.Count != 1 || setupField[0] != "1" || form[IntentKey].Count > 1 || form[ReturnToKey].Count > 1)
            {
                return false;
            }
            var routes = context.RequestServices.GetRequiredService<PaneRoutes>();
            setup = AccountSetupContext.Read(routes, form[IntentKey].FirstOrDefault(), form[ReturnToKey].FirstOrDefault()) with
            {
                FromChooser = form[ConnectionRoutes.FromChooserQuery] == "true",
            };
            if (setup.Unavailable || form.ContainsKey(ReturnToKey) && setup.ReturnTo is null
                || setup.Intent is { } intent && !scopes.SupportedForSetup(provider).Contains(intent.ReadAccess))
            {
                return false;
            }
        }
        else if (form.ContainsKey(IntentKey) || form.ContainsKey(ReturnToKey))
        {
            return false;
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in form[AccessKey])
        {
            if (id is null || !scopes.SupportsArea(provider, id))
            {
                return false;
            }
            ids.Add(id);
        }
        foreach (var (name, values) in form)
        {
            const string prefix = AccessKey + ".";
            if (!name.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }
            var read = name[prefix.Length..];
            if (scopes.Area(read) is not { WriteId: { } write } || !scopes.SupportsArea(provider, read)
                || values.Count != 1 || values[0] is not { } id)
            {
                return false;
            }
            if (id == "0")
                continue;
            if ((id != read && id != write) || !scopes.SupportsArea(provider, id))
                return false;
            ids.Add(id);
        }
        selected = scopes.IncludingReads(new(ids));
        return scopes.Supported(provider).Contains(selected);
    }

    internal static void SetSetup(AuthenticationProperties properties, AccountSetupContext? setup)
    {
        if (setup is not null)
        {
            properties.SetString(SetupKey, "1");
            if (setup.IntentKey is { } intentKey)
                properties.SetString(IntentKey, intentKey);
            if (setup.ReturnTo is { } returnTo)
                properties.SetString(ReturnToKey, returnTo);
            if (setup.FromChooser && setup.ReturnTo is null)
                properties.SetString(ConnectionRoutes.FromChooserQuery, "true");
        }
    }

    internal static string AccountsUrl(HttpContext context, string outcome, AuthenticationProperties? properties = null)
    {
        var prefix = context.Request.PathBase;
        if (properties?.GetString(SetupKey) != "1")
            return QueryHelpers.AddQueryString($"{prefix}/{AccountSetupLinks.AccountsHref[2..]}", "accounts", outcome);

        var fromChooser = properties.GetString(ConnectionRoutes.FromChooserQuery);
        if (fromChooser == "true" && properties.GetString(SavedAliasKey) is { } alias)
            return QueryHelpers.AddQueryString($"{prefix}/{AccountSetupLinks.AccountHref(alias)[2..]}", "accounts", outcome);

        return QueryHelpers.AddQueryString($"{prefix}/{AccountSetupLinks.AddPath}", new Dictionary<string, string?>
        {
            ["accounts"] = outcome,
            [IntentKey] = properties.GetString(IntentKey),
            [ReturnToKey] = properties.GetString(ReturnToKey),
            ["account"] = properties.GetString(ConnectionKey),
            [ConnectionRoutes.FromChooserQuery] = fromChooser,
        });
    }

    internal const string SavedAliasKey = "saved-account";

    private static void ReturnToAccounts(HttpContext context, string outcome, AuthenticationProperties? properties) =>
        context.Response.Redirect(AccountsUrl(context, outcome, properties));

    internal static void SetResponseHeaders(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
    }
}

internal static class CredentialAccountEndpoints
{
    private const int MaxFormBytes = 32 * 1024;
    private const string ConfirmationField = "credentialConfirmation";
    internal const string RouteSegment = "/credentials";

    internal static void Map(RouteGroupBuilder accounts)
    {
        var routes = accounts.MapGroup(RouteSegment);
        routes.MapPost("/{provider}/connect", (string provider, HttpContext context, IAntiforgery antiforgery,
            ConnectedAccountSettings settings, ConnectedAccountScopes scopes, CredentialAccountHttp http, OwnerSessions sessions,
            CredentialConfirmations confirmations, CredentialAccountConfirmation confirmation) =>
            SaveAsync(provider, null, context, antiforgery, settings, scopes, http, sessions, confirmations, confirmation));
        routes.MapPost("/{provider}/reconnect/{id:guid}", (string provider, Guid id, HttpContext context, IAntiforgery antiforgery,
            ConnectedAccountSettings settings, ConnectedAccountScopes scopes, CredentialAccountHttp http, OwnerSessions sessions,
            CredentialConfirmations confirmations, CredentialAccountConfirmation confirmation) =>
            SaveAsync(provider, id, context, antiforgery, settings, scopes, http, sessions, confirmations, confirmation));
        routes.MapPost("/check/{id:guid}", CheckSavedAsync);
    }

    private static async Task<IResult> CheckSavedAsync(Guid id, HttpContext context, IAntiforgery antiforgery, OwnerSessions sessions)
    {
        if (OwnerSessions.GetSessionId(context.User) is not { } sessionId || !sessions.IsActive(sessionId))
            return Results.Forbid();
        ConnectedAccountOAuth.SetResponseHeaders(context);
        if (!await HasValidFormAsync(context, antiforgery))
            return Results.BadRequest();

        var ct = context.RequestAborted;
        var alias = id.ToString("N");
        var account = await context.GetTayOsUser().ReadAccountAsync(alias, ct);
        if (account?.Features.Get<ICredentialConnectionCheck>() is not { } check)
            return Results.NotFound();

        string outcome;
        try
        {
            outcome = await check.CheckAsync(ct) ? "credential-check-ok" : "credential-check-failed";
        }
        catch (ProviderDisabledException)
        {
            outcome = "provider-disabled";
        }
        catch (DestinationBlockedException)
        {
            outcome = "credential-invalid";
        }
        catch (AccountProviderException ex)
        {
            outcome = ex.Failure switch
            {
                AccountProviderFailure.ReconnectRequired => "credential-check-rejected",
                AccountProviderFailure.Transient => "credential-unavailable",
                AccountProviderFailure.NotFound or AccountProviderFailure.ConnectionChanged => "connection-changed",
                _ => "credential-check-failed",
            };
        }

        return Results.LocalRedirect(QueryHelpers.AddQueryString(
            $"{context.Request.PathBase}/{AccountSetupLinks.AccountHref(alias)[2..]}", "accounts", outcome));
    }

    private static async Task<IResult> SaveAsync(string providerId, Guid? id, HttpContext context, IAntiforgery antiforgery,
        ConnectedAccountSettings settings, ConnectedAccountScopes scopes, CredentialAccountHttp http, OwnerSessions sessions,
        CredentialConfirmations confirmations, CredentialAccountConfirmation confirmation)
    {
        var fields = settings.CredentialProviders.SingleOrDefault(provider => provider.Kind.Id == providerId)?.CredentialFields;
        if (fields is null)
            return Results.NotFound();
        if (OwnerSessions.GetSessionId(context.User) is not { } sessionId || !sessions.IsActive(sessionId))
            return Results.Forbid();

        ConnectedAccountOAuth.SetResponseHeaders(context);
        if (!await HasValidFormAsync(context, antiforgery))
            return Results.BadRequest();

        var ct = context.RequestAborted;
        var form = await context.Request.ReadFormAsync(ct);
        var user = context.GetTayOsUser();
        var binding = new CredentialConfirmations.Binding(user.Id, sessionId, providerId, id);
        if (form.TryGetValue(ConfirmationField, out var tickets))
        {
            if (!sessions.IsActive(sessionId))
                return Results.Forbid();
            if (tickets.Count != 1 || tickets[0] is not { } ticket || confirmations.Take(binding, ticket) is not { } confirmed)
                return Results.LocalRedirect(ConnectedAccountOAuth.AccountsUrl(context, "credential-confirmation-expired"));
            return await CommitAsync(confirmed);
        }

        var properties = new AuthenticationProperties();
        IResult Outcome(string outcome) => Results.LocalRedirect(ConnectedAccountOAuth.AccountsUrl(context, outcome, properties));
        var privateConfirmations = form[CredentialAccountConfirmation.FormKey];
        CredentialAccountConfirmation.Pending? pending = null;
        ConnectedAccountAccess access;
        if (privateConfirmations.Count != 0)
        {
            if (privateConfirmations.Count != 1 || !Guid.TryParseExact(privateConfirmations[0], "N", out var confirmationId))
                return Results.BadRequest();
            pending = confirmation.Take(confirmationId, user.Id, sessionId, providerId, id);
            if (pending is null)
                return Outcome("credential-confirmation-expired");
            properties = pending.Properties;
            access = pending.Access;
        }
        else if (!ConnectedAccountOAuth.TryReadSelection(providerId, context, form, scopes, out var setup, out var selection))
        {
            return Results.BadRequest();
        }
        else
        {
            ConnectedAccountOAuth.SetSetup(properties, setup);
            if (id is { } connectionId)
                properties.SetString(ConnectedAccountOAuth.ConnectionKey, connectionId.ToString("N"));
            if (selection.IsEmpty || setup?.Intent is { } intent && !selection.Contains(intent.ReadAccess))
                return Outcome("select-access");
            access = selection;
        }

        ReconnectTarget? target = null;
        if (id is { } alias)
        {
            target = await user.AccountStore(providerId).GetReconnectTargetAsync(alias.ToString("N"), ct);
            if (target is null)
                return Results.NotFound();
        }
        if (pending is not null && pending.Target != target)
            return Outcome("connection-changed");

        var choices = user.Providers;
        if (!await choices.IsEnabledAsync(providerId, ct))
            return Outcome("provider-disabled");
        if (context.RequestServices.GetKeyedService<IAccountProvider>(providerId) is not ICredentialAccountProvider provider)
            return Results.NotFound();

        string? name;
        ServerAccountCredential credential;
        IReadOnlyDictionary<string, string> input;
        if (pending is not null)
        {
            credential = pending.Credential;
            name = pending.DisplayName;
            input = pending.Input;
        }
        else
        {
            var submitted = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in fields)
            {
                var posted = form[field.FormName];
                var value = posted.FirstOrDefault();
                if (posted.Count > 1 || value is { Length: > 4096 } || field.Required && string.IsNullOrWhiteSpace(value))
                    return Outcome("credential-invalid");
                if (value is { Length: > 0 })
                    submitted.Add(field.Name, value);
            }
            input = submitted;

            var names = form["displayName"];
            name = names.FirstOrDefault()?.Trim();
            if (names.Count > 1 || name is { Length: > 256 } || name?.Any(char.IsControl) == true)
                return Outcome("credential-invalid");

            if (provider.RefuseInput(input) is { } refusal)
                return ShowDecision(context, "Key refused", refusal,
                    ConnectedAccountOAuth.AccountsUrl(context, "credential-refused", properties));

            try
            {
                if (provider.Validate(input) is not { } validated || http.Normalize(validated, provider.CredentialHeader) is not { } normalized)
                    return Outcome("credential-invalid");
                credential = normalized;
                if (await http.ResolveAsync(credential, ct) is { } pin)
                {
                    // Only an exchanging provider needs the submitted fields after the owner confirms; they stay in memory.
                    IReadOnlyDictionary<string, string> retained = provider is ICredentialAccountExchange
                        ? input : new Dictionary<string, string>(StringComparer.Ordinal);
                    return confirmation.Prompt(context, antiforgery, new(user.Id, sessionId, providerId, id, target,
                        credential with { ConfirmedAddress = pin.ToString() }, access, name, properties, retained));
                }
            }
            catch (Exception ex) when (ex is DestinationBlockedException or FormatException)
            {
                return Outcome("credential-invalid");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is SocketException or OperationCanceledException)
            {
                return Outcome("credential-unavailable");
            }
        }

        (ServerAccountCredential Credential, CredentialVerification Verification)? result;
        try
        {
            result = await http.VerifyAsync(provider, credential, input, access, ct,
                token => choices.RequireEnabledAsync(new(provider.Kind.Id, provider.Kind.Label), token));
        }
        catch (ProviderDisabledException)
        {
            return Outcome("provider-disabled");
        }
        catch (DestinationBlockedException)
        {
            return Outcome("credential-invalid");
        }
        catch (Exception ex) when (ex is AccountProviderException { Failure: AccountProviderFailure.Transient }
            || ex is HttpRequestException request && (request.StatusCode is null || (int)request.StatusCode >= 500)
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return Outcome("credential-unavailable");
        }
        catch (Exception ex) when (ex is AccountProviderException or HttpRequestException or FormatException)
        {
            return Outcome("credential-verification-failed");
        }
        if (result is not { } verified)
            return Outcome("credential-verification-failed");

        if (!sessions.IsActive(sessionId))
            return Results.Forbid();

        if (verified.Verification is CredentialVerification.Refused refused)
            return ShowDecision(context, "Key refused", refused.Reason, ConnectedAccountOAuth.AccountsUrl(context, "credential-refused", properties));

        var profile = verified.Verification switch
        {
            CredentialVerification.Accepted accepted => accepted.Profile,
            CredentialVerification.Confirm confirm => confirm.Profile,
            _ => null,
        };
        if (profile is null || string.IsNullOrWhiteSpace(profile.Id) || profile.Id.Length > 255)
            return Outcome("credential-verification-failed");

        var display = string.IsNullOrEmpty(name) ? profile.DisplayName : name;
        var values = new CredentialConfirmations.Verified(profile with { DisplayName = display }, verified.Credential, access,
            target, new Dictionary<string, string?>(properties.Items));
        if (verified.Verification is CredentialVerification.Confirm warning)
        {
            if (confirmations.Issue(binding, values) is not { } ticket)
                return Outcome("credential-confirmation-expired");
            return ShowDecision(context, "Confirm this key", warning.Warning,
                ConnectedAccountOAuth.AccountsUrl(context, "credential-confirmation-cancelled", properties),
                ticket, antiforgery.GetAndStoreTokens(context));
        }
        return await CommitAsync(values);

        async Task<IResult> CommitAsync(CredentialConfirmations.Verified values)
        {
            var savedProperties = new AuthenticationProperties(values.Setup);
            IResult Finish(string outcome) => Results.LocalRedirect(ConnectedAccountOAuth.AccountsUrl(context, outcome, savedProperties));
            if (values.Access.IsEmpty || !scopes.Supported(providerId).Contains(values.Access))
                return Finish("credential-invalid");
            if (!sessions.IsActive(sessionId))
                return Results.Forbid();
            var saved = await user.CredentialAccountStore(providerId)
                .SaveCredentialAsync(values.Target, values.Profile, values.Credential, values.Access, ct);
            if (saved.Alias is { } savedAlias)
                savedProperties.SetString(ConnectedAccountOAuth.SavedAliasKey, savedAlias);
            return Finish(saved.Outcome switch
            {
                "already-connected" => "credential-already-connected",
                "account-mismatch" => "credential-account-mismatch",
                "reconnected" => "credential-updated",
                "connected" when (values.Access & scopes.SupportedForSetup(providerId)).IsEmpty => "credential-connected",
                _ => saved.Outcome,
            });
        }
    }

    private static async Task<bool> HasValidFormAsync(HttpContext context, IAntiforgery antiforgery)
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit
            && (limit.MaxRequestBodySize is null || limit.MaxRequestBodySize > MaxFormBytes))
            limit.MaxRequestBodySize = MaxFormBytes;
        return context.Request.HasFormContentType && !(context.Request.ContentLength > MaxFormBytes)
            && await antiforgery.IsRequestValidAsync(context);
    }

    private static IResult ShowDecision(HttpContext context, string title, string message, string back,
        string? ticket = null, AntiforgeryTokenSet? tokens = null)
    {
        static string Encode(string value) => HtmlEncoder.Default.Encode(value);

        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
        var form = ticket is not null && tokens?.RequestToken is { } forgery ? $"""
            <form method="post" action="{Encode(context.Request.PathBase + context.Request.Path)}">
              <input type="hidden" name="{Encode(tokens.FormFieldName)}" value="{Encode(forgery)}">
              <input type="hidden" name="{ConfirmationField}" value="{Encode(ticket)}">
              <button type="submit">Confirm and save</button>
            </form>
            """ : string.Empty;
        return Results.Content($"""
            <!doctype html>
            <html lang="en">
            <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>{title}</title></head>
            <body><main><h1>{title}</h1><p>{Encode(message)}</p>{form}<a href="{Encode(back)}">Back to accounts</a></main></body>
            </html>
            """, "text/html; charset=utf-8");
    }
}

/// <summary>Short-lived, single-use confirmation for the exact verified credential and access selection.</summary>
internal sealed class CredentialConfirmations(IDataProtectionProvider protection, TimeProvider time) : IDisposable
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private readonly IDataProtector _protector = protection.CreateProtector("TaylorOS.CredentialConfirmation.v1");
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 256 });
    private readonly Lock _gate = new();

    internal sealed record Binding(Guid Owner, string Session, string Provider, Guid? Connection);
    internal sealed record Verified(ProviderAccount Profile, ServerAccountCredential Credential, ConnectedAccountAccess Access,
        ReconnectTarget? Target, Dictionary<string, string?> Setup);
    private sealed record ProtectedSelection(ProviderAccount Profile, ServerAccountCredential Credential, string[] AccessIds,
        ReconnectTarget? Target, Dictionary<string, string?> Setup);
    private sealed record Entry(Binding Binding, DateTimeOffset ExpiresAt, byte[] ProtectedValues);

    public string? Issue(Binding binding, Verified verified)
    {
        var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var selection = new ProtectedSelection(verified.Profile, verified.Credential, [.. verified.Access.Ids],
            verified.Target, verified.Setup);
        var entry = new Entry(binding, time.GetUtcNow() + Lifetime, _protector.Protect(JsonSerializer.SerializeToUtf8Bytes(selection)));
        _cache.Set(ticket, entry, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = Lifetime });
        return _cache.TryGetValue(ticket, out _) ? ticket : null;
    }

    public Verified? Take(Binding binding, string ticket)
    {
        if (ticket.Length != 64)
            return null;

        Entry entry;
        lock (_gate)
        {
            if (_cache.Get<Entry>(ticket) is not { } found || found.Binding != binding)
                return null;
            entry = found;
            _cache.Remove(ticket);
        }

        if (entry.ExpiresAt <= time.GetUtcNow()
            || JsonSerializer.Deserialize<ProtectedSelection>(_protector.Unprotect(entry.ProtectedValues)) is not { AccessIds: { } ids } selection
            || ids.Any(id => !AccountAccessDefinition.IsValidId(id)))
            return null;

        return new(selection.Profile, selection.Credential, new(ids), selection.Target, selection.Setup);
    }

    public void Dispose() => _cache.Dispose();
}

internal sealed class CredentialAccountConfirmation(TimeProvider time) : IDisposable
{
    internal const string FormKey = "confirmPrivateConnection";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private readonly MemoryCache _pending = new(new MemoryCacheOptions { SizeLimit = 128, Clock = new CacheClock(time) });
    private readonly object _gate = new();

    internal sealed record Pending(Guid Owner, string Session, string Provider, Guid? Connection, ReconnectTarget? Target,
        ServerAccountCredential Credential, ConnectedAccountAccess Access, string? DisplayName, AuthenticationProperties Properties,
        IReadOnlyDictionary<string, string> Input)
    {
        public override string ToString() => nameof(Pending);
    }

    internal IResult Prompt(HttpContext context, IAntiforgery antiforgery, Pending pending)
    {
        var id = Guid.NewGuid();
        lock (_gate)
        {
            _pending.Set(id, pending, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = Lifetime });
            if (!_pending.TryGetValue(id, out _))
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        var tokens = antiforgery.GetAndStoreTokens(context);
        var encode = HtmlEncoder.Default;
        var action = encode.Encode(context.Request.PathBase.Add(context.Request.Path).ToUriComponent());
        var origin = encode.Encode(pending.Credential.Address.GetLeftPart(UriPartial.Authority));
        var address = encode.Encode(pending.Credential.ConfirmedAddress!);
        var warning = pending.Credential.Address.Scheme == "http"
            ? "<p><strong>Warning:</strong> HTTP sends credentials and data without encryption on the local network.</p>"
            : "";
        var cancel = encode.Encode(ConnectedAccountOAuth.AccountsUrl(context, "denied", pending.Properties));
        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";
        return Results.Content($"""
            <!doctype html>
            <html lang="en">
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Confirm private connection</title>
            <main>
              <h1>Confirm private connection</h1>
              <p>Taylor OS will connect to <strong>{origin}</strong> at the pinned address <strong>{address}</strong>.
                 Continue only if this is the service you intended to connect.</p>
              {warning}
              <form method="post" action="{action}">
                <input type="hidden" name="{encode.Encode(tokens.FormFieldName)}" value="{encode.Encode(tokens.RequestToken!)}">
                <input type="hidden" name="{FormKey}" value="{id:N}">
                <button type="submit">Confirm and connect</button>
                <a href="{cancel}">Cancel</a>
              </form>
            </main>
            </html>
            """, "text/html; charset=utf-8");
    }

    internal Pending? Take(Guid id, Guid owner, string session, string provider, Guid? connection)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue<Pending>(id, out var pending) || pending is null
                || pending.Owner != owner || pending.Session != session || pending.Provider != provider || pending.Connection != connection)
                return null;
            _pending.Remove(id);
            return pending;
        }
    }

    public void Dispose() => _pending.Dispose();

    private sealed class CacheClock(TimeProvider time) : Microsoft.Extensions.Internal.ISystemClock
    {
        public DateTimeOffset UtcNow => time.GetUtcNow();
    }
}

internal sealed class ConnectedAccountOAuthHandler(
    IOptionsMonitor<OAuthOptions> options, ILoggerFactory logger, UrlEncoder encoder,
    ConnectedAccountSettings settings, ConnectedAccountScopes scopes, TayOsUsers users, OwnerSessions sessions,
    ITransientFailureDetector transientFailures)
    : OAuthHandler<OAuthOptions>(options, logger, encoder)
{
    private const int MaxProfileBytes = 1024 * 1024;
    private ConnectedAccountRegistration Registration => settings.Enabled.Single(p => p.Scheme == Scheme.Name);

    protected override async Task<HandleRequestResult> HandleRemoteAuthenticateAsync()
    {
        ConnectedAccountOAuth.SetResponseHeaders(Context);
        var code = Request.Query["code"];
        var error = Request.Query["error"];
        if (!HttpMethods.IsGet(Request.Method) || !Registration.MatchesOrigin(Request)
            || Request.Path.Value != Registration.CallbackPath || Request.Query["state"].Count != 1
            || !(code is { Count: 1 } && !string.IsNullOrEmpty(code[0]) && error.Count == 0
                || error is { Count: 1 } && !string.IsNullOrEmpty(error[0]) && code.Count == 0))
        {
            return Reject("invalid callback");
        }

        var properties = Options.StateDataFormat.Unprotect(Request.Query["state"].ToString());
        var now = TimeProvider.GetUtcNow();
        if (properties?.IssuedUtc is not { } issued || issued > now || issued + ConnectedAccountOAuth.FlowLifetime <= now
            || properties.GetString(ConnectedAccountOAuth.SessionKey) is not { } sessionId
            || !TryReadSelection(properties, out _))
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
        if (error.Count == 1)
        {
            if (!ValidateCorrelationId(properties))
                return Reject("invalid callback correlation");
            if (error[0] == "access_denied")
                properties.SetString(ConnectedAccountOAuth.OutcomeKey, "denied");
            return Reject("provider did not authorize the connection", properties);
        }

        try
        {
            // Remote authentication runs before the normal request-user middleware.
            await using var owner = await users.OpenAsync(user, Context.RequestAborted);
            var previous = Context.Features.Get<ITayOsUser>();
            Context.Features.Set<ITayOsUser>(owner);
            try
            {
                // The framework validates its correlation cookie before it calls ExchangeCodeAsync.
                var result = await base.HandleRemoteAuthenticateAsync();
                return result.Succeeded ? result : Reject("correlation, token exchange or account verification failed", properties);
            }
            finally
            {
                Context.Features.Set(previous);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or FormatException or AuthenticationFailureException
            || ex is OperationCanceledException && !Context.RequestAborted.IsCancellationRequested)
        {
            return Reject("provider request failed", properties);
        }
        catch (AccountProviderException ex)
        {
            return Reject($"provider reported {ex.Failure}", properties);
        }
        catch (ProviderDisabledException)
        {
            properties.SetString(ConnectedAccountOAuth.OutcomeKey, "provider-disabled");
            return Reject("provider disabled by owner", properties);
        }
        catch (Exception ex) when (transientFailures.IsTransient(ex) || PersistenceAccessException.IsWriteConflict(ex))
        {
            return Reject("account store temporarily unavailable", properties);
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

        var user = Context.GetTayOsUser();
        await user.Providers.RequireEnabledAsync(new(Registration.ProviderId, Registration.Provider.Kind.Label), Context.RequestAborted);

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

    private async Task<ProviderAccount?> GetProfileAsync(string accessToken, JsonElement tokenResponse, CancellationToken ct)
    {
        var custom = Registration.Provider.Profile;
        if (custom is { Endpoint: null })
            return custom.Read(tokenResponse, null);

        using var json = await ReadProfileAsync(accessToken, custom?.Headers, ct);
        if (json is null)
            return null;

        return custom is null ? ReadUserInfo(json.RootElement) : custom.Read(tokenResponse, json.RootElement);
    }

    private async Task<JsonDocument?> ReadProfileAsync(string accessToken, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Options.UserInformationEndpoint);
        if (headers is not null)
            foreach (var (name, value) in headers)
                request.Headers.Add(name, value);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (request.Headers.Accept.Count == 0)
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var deadline = new CancellationTokenSource(Options.BackchannelTimeout, TimeProvider);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var token = timeout.Token;
        using var response = await Backchannel.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        ProviderResponses.ThrowIfUnavailable(response);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        }
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxProfileBytes)
        {
            return null;
        }

        try
        {
            await response.Content.LoadIntoBufferAsync(MaxProfileBytes, token);
            using var body = await response.Content.ReadAsStreamAsync(token);
            return await JsonDocument.ParseAsync(body, cancellationToken: token);
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded })
        {
            return null;
        }
    }

    private static ProviderAccount? ReadUserInfo(JsonElement json)
    {
        var subject = ProviderResponses.ReadString(json, "sub");
        var email = DisplayText(ProviderResponses.ReadString(json, "email"));
        var name = DisplayText(ProviderResponses.ReadString(json, "name"));
        return subject is null ? null : new ProviderAccount(subject, email ?? name ?? "Connected account");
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
            || response.Response is not { } json || !TryReadSelection(properties, out var selected))
        {
            throw new AuthenticationFailureException("The provider did not return the required delegated grant.");
        }

        var granted = scopes.Granted(json.RootElement, registration.ProviderId, selected, registration.Provider.GrantedScopeDelimiter);
        if (granted == ConnectedAccountAccess.None)
        {
            Logger.LogWarning("Connected-account OAuth for {Provider} returned no usable selected access.", registration.ProviderId);
            return Ticket("no-access");
        }

        var ct = Context.RequestAborted;
        var user = Context.GetTayOsUser();
        await user.Providers.RequireEnabledAsync(new(registration.ProviderId, registration.Provider.Kind.Label), ct);
        var profile = await GetProfileAsync(access, json.RootElement, ct);
        if (profile?.Id is not { Length: > 0 and <= 255 } subject || subject.Any(c => c is <= ' ' or > '~')
            || !sessions.IsActive(properties.GetString(ConnectedAccountOAuth.SessionKey)!))
        {
            throw new AuthenticationFailureException("The delegated account or owner session is no longer valid.");
        }

        if (registration.Provider.Profile is not null)
            profile = profile with { DisplayName = DisplayText(profile.DisplayName) ?? "Connected account" };

        var target = properties.GetString(ConnectedAccountOAuth.ConnectionKey) is { } id
            ? new ReconnectTarget(id, Guid.ParseExact(properties.GetString(ConnectedAccountOAuth.RevisionKey)!, "N")) : null;
        var tokens = new DelegatedTokens(access, refresh, TimeProvider.GetUtcNow().AddSeconds(seconds), registration.Provider.ClientId);
        var store = user.AccountStore(registration.ProviderId);
        var saved = await store.SaveGrantAsync(target, profile, tokens, ct, granted);
        var outcome = saved.Outcome;
        if (saved.Alias is { } savedAlias)
            properties.SetString(ConnectedAccountOAuth.SavedAliasKey, savedAlias);
        if (granted != selected && outcome is "connected" or "reconnected")
        {
            outcome = $"{outcome}-partial";
        }
        return Ticket(outcome);

        AuthenticationTicket Ticket(string outcome)
        {
            properties.Items[ConnectedAccountOAuth.OutcomeKey] = outcome;
            return new AuthenticationTicket(new ClaimsPrincipal(identity), properties, Scheme.Name);
        }
    }

    private bool TryReadSelection(AuthenticationProperties properties, out ConnectedAccountAccess selected)
    {
        selected = default;
        if (properties.GetString(ConnectedAccountOAuth.AccessKey)?.Split(',') is not { } ids
            || ids.Any(id => !scopes.SupportsArea(Registration.ProviderId, id)))
            return false;
        selected = new(ids);
        return !selected.IsEmpty && selected == scopes.IncludingReads(selected)
            && scopes.Supported(Registration.ProviderId).Contains(selected);
    }

    private HandleRequestResult Reject(string reason, AuthenticationProperties? properties = null)
    {
        Logger.LogWarning("Connected-account OAuth for {Provider} did not complete: {Reason}.", Registration.ProviderId, reason);
        return HandleRequestResult.Fail("Could not verify the connected-account request.", properties);
    }
}
