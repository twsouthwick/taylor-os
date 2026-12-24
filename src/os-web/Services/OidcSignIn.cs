using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using TayOs.Data;

namespace TayOs.Services;

internal sealed class OidcSignIn(string? authority, string? issuer, string? clientId, string? clientSecret)
{
    internal const string CookieScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    internal const string OidcScheme = OpenIdConnectDefaults.AuthenticationScheme;
    internal const string ReturnUrlParameter = "ReturnUrl";
    internal static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(8);

    public bool Enabled =>
        IsHttpsUrl(authority) && IsHttpsUrl(issuer) && issuer!.Length <= 512
        && !string.IsNullOrWhiteSpace(clientId) && !string.IsNullOrWhiteSpace(clientSecret);

    public string ChallengePath => Enabled ? "/auth/sign-in" : "/sign-in";

    private bool HasSettings => authority is not null || issuer is not null || clientId is not null || clientSecret is not null;
    private string? Issuer => issuer;

    internal static void AddServices(WebApplicationBuilder builder)
    {
        var settings = new OidcSignIn(
            Environment.GetEnvironmentVariable("TAYOS_OIDC_AUTHORITY"),
            Environment.GetEnvironmentVariable("TAYOS_OIDC_ISSUER"),
            Environment.GetEnvironmentVariable("TAYOS_OIDC_CLIENT_ID"),
            Environment.GetEnvironmentVariable("TAYOS_OIDC_CLIENT_SECRET"));
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton<AppUserStore>();
        builder.Services.AddSingleton<OwnerSessions>();
        builder.Services.AddOptions<CookieAuthenticationOptions>(CookieScheme)
            .Configure<OwnerSessions>((options, sessions) => options.SessionStore = sessions);

        builder.Services.AddAuthorizationBuilder().AddPolicy(OwnerIdentity.Policy, policy => policy
            .RequireAuthenticatedUser()
            .RequireAssertion(context => OwnerIdentity.GetOwnerId(context.User) is not null));
        var auth = builder.Services.AddAuthentication(CookieScheme).AddCookie(options =>
        {
            options.LoginPath = settings.ChallengePath;
            options.Cookie.Name = "__Host-TaylorOs";
            options.Cookie.Path = "/";
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.ExpireTimeSpan = SessionLifetime;
            options.SlidingExpiration = false;
            options.Events.OnRedirectToLogin = context =>
            {
                if (context.Request.Path.StartsWithSegments("/_blazor"))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                }
                else
                {
                    context.Response.Redirect(context.RedirectUri);
                }

                return Task.CompletedTask;
            };
            options.Events.OnValidatePrincipal = context =>
            {
                if (!settings.Enabled || context.Principal is not { } principal
                    || OwnerIdentity.GetOwnerId(principal) is null
                    || OwnerSessions.GetSessionId(principal) is null
                    || principal.FindFirst(OwnerIdentity.ClaimType)?.Issuer != settings.Issuer)
                {
                    context.RejectPrincipal();
                }

                return Task.CompletedTask;
            };
        });
        if (settings.Enabled)
        {
            auth.AddOpenIdConnect(OidcScheme, options => settings.Configure(options));
        }
    }

    internal static void MapEndpoints(WebApplication app)
    {
        var settings = app.Services.GetRequiredService<OidcSignIn>();
        if (!settings.Enabled && settings.HasSettings)
        {
            app.Logger.LogWarning("OIDC sign-in is disabled. Set valid HTTPS values for TAYOS_OIDC_AUTHORITY and TAYOS_OIDC_ISSUER, and set TAYOS_OIDC_CLIENT_ID and TAYOS_OIDC_CLIENT_SECRET.");
        }

        app.MapGet("/auth/sign-in", ([FromQuery(Name = ReturnUrlParameter)] string? returnUrl) => settings.Enabled
            ? Results.Challenge(new AuthenticationProperties { RedirectUri = SafeReturnUrl(returnUrl) }, [OidcScheme])
            : Results.StatusCode(StatusCodes.Status503ServiceUnavailable)).AllowAnonymous();

        app.MapPost("/auth/sign-out", async (HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context))
            {
                return Results.BadRequest();
            }

            // Removing the server-side session also aborts the owner's open circuits in other tabs.
            return Results.SignOut(new AuthenticationProperties { RedirectUri = "/sign-in" }, [CookieScheme]);
        }).RequireAuthorization(OwnerIdentity.Policy);
    }

    internal void Configure(OpenIdConnectOptions options)
    {
        options.Authority = authority;
        options.ClientId = clientId;
        options.ClientSecret = clientSecret;
        options.SignInScheme = CookieScheme;
        options.RequireHttpsMetadata = true;
        options.ResponseType = OpenIdConnectResponseType.Code;
        options.ResponseMode = OpenIdConnectResponseMode.Query;
        options.UsePkce = true;
        options.MapInboundClaims = false;
        options.ClaimActions.Clear();
        options.Scope.Add("email");
        options.TokenValidationParameters.ValidateIssuer = true;
        options.TokenValidationParameters.ValidIssuer = Issuer;
        options.TokenValidationParameters.IssuerValidator = (issuer, _, _) =>
            issuer == Issuer ? issuer : throw new SecurityTokenInvalidIssuerException(
                "The ID token does not have the configured issuer.");
        options.TokenValidationParameters.ValidateAudience = true;
        options.TokenValidationParameters.ValidAudience = clientId;
        options.TokenValidationParameters.IgnoreTrailingSlashWhenValidatingAudience = false;
        options.Events.OnTokenValidated = context =>
        {
            var subject = context.Principal?.FindAll("sub").Take(2).ToArray();
            if (context.SecurityToken.Issuer != Issuer || subject is not [{ Value: { Length: > 0 and <= 255 } sub }]
                || string.IsNullOrWhiteSpace(sub) || sub.Any(c => c is not (> '\0' and <= '\x7f')))
            {
                context.Fail("The identity must have the configured issuer and one valid subject.");
                return Task.CompletedTask;
            }

            var email = context.Principal!.FindFirst("email")?.Value;
            if (email is { Length: > 320 } || email?.Contains('\0') == true)
            {
                email = null;
            }

            // Defer provisioning to TicketReceived, after the OIDC handler finishes protocol/nonce validation.
            var identity = new ClaimsIdentity([new Claim("sub", sub)], OidcScheme);
            if (email is not null)
            {
                identity.AddClaim(new Claim("email", email));
            }

            context.Principal = new ClaimsPrincipal(identity);
            return Task.CompletedTask;
        };
        options.Events.OnTicketReceived = async context =>
        {
            var subject = context.Principal?.FindFirst("sub")?.Value;
            if (subject is null)
            {
                context.Fail("The validated identity has no subject.");
                return;
            }

            var email = context.Principal!.FindFirst("email")?.Value;
            var scopes = context.HttpContext.RequestServices.GetRequiredService<IServiceScopeFactory>();
            await using var scope = await scopes.CreateSystemScopeAsync();
            var users = scope.ServiceProvider.GetRequiredService<AppUserStore>();
            var ownerId = await users.ResolveAsync(Issuer!, subject, email, context.HttpContext.RequestAborted);
            var identity = new ClaimsIdentity(CookieScheme);
            identity.AddClaim(new Claim(OwnerIdentity.ClaimType, ownerId.ToString(), ClaimValueTypes.String, Issuer!));
            if (!string.IsNullOrWhiteSpace(email))
            {
                identity.AddClaim(new Claim(ClaimTypes.Name, email));
            }

            context.Principal = new ClaimsPrincipal(identity);
        };
        options.Events.OnRemoteFailure = context =>
        {
            context.HandleResponse();
            context.HttpContext.RequestServices.GetRequiredService<ILogger<OidcSignIn>>()
                .LogWarning("OIDC sign-in was rejected ({FailureType}).", context.Failure?.GetType().Name);
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return context.Response.WriteAsync("Taylor OS could not verify this sign-in.");
        };
    }

    /// <summary>
    /// Returns <paramref name="returnUrl"/> when it is a same-origin path (with optional query), otherwise <c>/</c>.
    /// Rejects absolute, protocol-relative and backslash URLs so sign-in can't become an open redirect.
    /// </summary>
    internal static string SafeReturnUrl(string? returnUrl)
    {
        if (returnUrl is not { Length: > 0 and <= 2048 } || returnUrl[0] != '/'
            || returnUrl.StartsWith("//", StringComparison.Ordinal)
            || returnUrl.Any(c => c == '\\' || char.IsControl(c))
            || IsSignInPath(returnUrl))
        {
            return "/";
        }

        return returnUrl;
    }

    private static bool IsSignInPath(string returnUrl)
    {
        var path = returnUrl.Split('?', '#')[0];
        return path.StartsWith("/auth/", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/auth", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/sign-in", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/sign-in/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHttpsUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && !string.IsNullOrEmpty(uri.Host)
        && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;
}

internal static class OidcSignInExtensions
{
    extension(WebApplicationBuilder builder)
    {
        /// <summary>Registers owner sign-in through OIDC, the owner cookie session and the owner authorization policy.</summary>
        public WebApplicationBuilder AddSignIn()
        {
            if (!builder.Services.Any(d => d.ServiceType == typeof(OidcSignIn)))
            {
                OidcSignIn.AddServices(builder);
            }
            return builder;
        }
    }

    extension(WebApplication app)
    {
        /// <summary>Maps the sign-in and sign-out endpoints, and logs why sign-in is disabled when its settings are invalid.</summary>
        public WebApplication MapSignIn()
        {
            OidcSignIn.MapEndpoints(app);
            return app;
        }
    }
}
