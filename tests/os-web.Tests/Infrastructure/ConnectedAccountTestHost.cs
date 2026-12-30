using NSubstitute;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Net.Http.Headers;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.Calendar;
using TayOs.Components.Panes.Mail;
using TayOs.Components.Panes.Tasks;
using TayOs.Components.Panes.Today;
using TayOs.Data;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests.Infrastructure;

internal sealed class ConnectedAccountTestHost(WebApplication app, ConnectedAccountSettings settings, bool inMemory) : IAsyncDisposable
{
    private const string Origin = "https://accounts.example.test";

    public ConnectedAccountRegistration Registration { get; } = Assert.Single(settings.Enabled);
    public ConnectedAccountSettings Settings => settings;
    public IServiceProvider Services => app.Services;
    public ConnectedAccountScopes Scopes => app.Services.GetRequiredService<ConnectedAccountScopes>();
    public ConnectedAccountAccess SupportedAccess => Scopes.Supported(Registration.ProviderId);
    public OwnerSessions Sessions => app.Services.GetRequiredService<OwnerSessions>();
    public FakeMailProvider Provider => app.Services.GetRequiredService<FakeMailProvider>();

    /// <summary>Starts the host with each signed-in user's scope resolving that user's store from <paramref name="stores"/>.</summary>
    public static async Task<ConnectedAccountTestHost> StartAsync(Func<Guid, IProviderAccountStore> stores, TimeProvider time,
        string provider = "google", bool inMemory = true, Action<ITayOsBuilder>? configure = null, bool optIn = true,
        AccountProviderRegistration? customOAuth = null, HttpMessageHandler? backchannel = null)
    {
        var variables = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["TAYOS_CONNECTED_ACCOUNTS_ORIGIN"] = Origin
        };
        if (customOAuth is null && provider == "graph")
        {
            variables["GRAPH_CLIENT_ID"] = "5fbae74a-af4a-4a65-a481-941aaf461bf8";
            variables["GRAPH_TENANT_ID"] = "common";
            variables["GRAPH_CLIENT_SECRET"] = "synthetic";
        }
        else if (customOAuth is null)
        {
            variables["GOOGLE_CLIENT_ID"] = "synthetic.apps.googleusercontent.com";
            variables["GOOGLE_CLIENT_SECRET"] = "synthetic";
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" }).UseSettings(variables);
        builder.RegisterTestAccountProviders();
        builder.TayOs.AddTestAccessAreas();
        if (customOAuth is not null)
            builder.TayOs.AddAccountProvider<FakeAccountProvider, SyntheticAccountRow>(customOAuth.Kind,
                _ => AccountProviderConfiguration.Valid(customOAuth));
        configure?.Invoke(builder.TayOs);
        var registration = Assert.Single(new ConnectedAccountSettings(builder.TayOs.AccountProviders, variables.GetValueOrDefault).Enabled);
        if (inMemory)
        {
            builder.WebHost.UseTestServer();
        }
        else
        {
            builder.WebHost.UseUrls("http://127.0.0.1:0");
        }

        builder.Services.AddOptions<CircuitOptions>();
        builder.Services.AddSingleton(time);
        builder.Services.AddSingleton<OwnerSessions>();
        builder.Services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        builder.Services.AddTaylorOsExecutionScopes();
        builder.Services.RemoveAll<IDatabaseMigration>();
        var oauthProviders = builder.TayOs.AccountProviders.Where(definition => definition.CredentialFields is null)
            .Select(definition => definition.Kind.Id).ToHashSet(StringComparer.Ordinal);
        var otherStores = Substitute.For<IProviderAccountStore>();
        builder.TayOs.UseAccountStores((owner, key) => !oauthProviders.Contains(key) ? null
            : key == registration.ProviderId ? stores(owner) : otherStores);
        builder.Services.AddSingleton<IDataProtectionProvider, EphemeralDataProtectionProvider>();
        builder.Services.AddSingleton<FakeMailProvider>();
        builder.AddConnectedAccounts();
        builder.Services.RemoveAllKeyed<IAccountProvider>(registration.ProviderId);
        builder.Services.AddKeyedSingleton<IAccountProvider>(registration.ProviderId, (services, _) =>
            new FakeAccountProvider(services.GetRequiredService<FakeMailProvider>()));
        builder.TayOs.UseFakeAccountLinks(optIn).AddUserFeatures();
        builder.Services.AddAuthentication(OidcSignIn.CookieScheme).AddCookie();
        builder.Services.AddOptions<CookieAuthenticationOptions>(OidcSignIn.CookieScheme)
            .Configure<OwnerSessions>((options, sessions) =>
            {
                options.SessionStore = sessions;
                options.TimeProvider = time;
            });
        builder.Services.AddAuthorizationBuilder().AddPolicy(OwnerIdentity.Policy,
            policy => policy.RequireAuthenticatedUser().RequireAssertion(c => OwnerIdentity.GetOwnerId(c.User) is not null));
        builder.Services.AddAntiforgery();
        builder.Services.AddPaneView<TayOs.Components.Panes.Settings.ConnectionsPaneView>().AddAccountsPaneInputs()
            .AddPaneView<CalendarPaneView>().AddPaneView<MailPaneView>().AddPaneView<TasksPaneView>().AddPaneView<TodayPaneView>();
        builder.Services.AddOptions<OAuthOptions>(registration.Scheme).Configure<FakeMailProvider>((options, provider) =>
        {
            options.TimeProvider = time;
            options.Backchannel = new HttpClient(backchannel ?? provider.OAuthEndpoints);
        });

        var app = builder.Build();
        try
        {
            if (!inMemory)
            {
                // Use the canonical HTTPS origin at the middleware boundary without any external DNS or certificate.
                app.Use((HttpContext context, RequestDelegate next) =>
                {
                    context.Request.Scheme = "https";
                    return next(context);
                });
            }

            app.UseAuthentication();
            app.Use(HttpCurrentUser.BindAsync);
            app.UseAuthorization();
            app.UseAntiforgery();
            ConnectedAccountOAuth.MapConnectedAccounts(app);
            app.MapGet("/test/sign-in/{owner:guid}", async (Guid owner, HttpContext context) =>
            {
                var identity = new ClaimsIdentity([new Claim(OwnerIdentity.ClaimType, owner.ToString())], OidcSignIn.CookieScheme);
                await context.SignInAsync(new ClaimsPrincipal(identity));
            });
            app.MapGet("/test/session", (HttpContext context, IAntiforgery antiforgery) => new BrowserSession(
                OwnerIdentity.GetOwnerId(context.User)!.Value, OwnerSessions.GetSessionId(context.User)!,
                antiforgery.GetAndStoreTokens(context).RequestToken!))
                .RequireAuthorization(OwnerIdentity.Policy);
            await app.StartAsync();
            return new ConnectedAccountTestHost(app, app.Services.GetRequiredService<ConnectedAccountSettings>(), inMemory);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    public async Task<Browser> SignInAsync(Guid owner)
    {
        var client = inMemory ? app.GetTestClient() : new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false
        });
        client.BaseAddress = new Uri(inMemory ? Origin : app.Urls.Single());
        var browser = new Browser(client);
        try
        {
            using var signedIn = await browser.SendAsync(HttpMethod.Get, $"/test/sign-in/{owner}");
            signedIn.EnsureSuccessStatusCode();
            browser.Session = await browser.ReadSessionAsync();
            return browser;
        }
        catch
        {
            browser.Dispose();
            throw;
        }
    }

    public async Task<Challenge> BeginAsync(Browser browser, string path, ConnectedAccountAccess? access = null,
        IEnumerable<string>? expectedScopes = null)
    {
        using var result = await browser.PostAsync(path, access: access ?? SupportedAccess);
        return ReadChallenge(result, expectedScopes ?? Scopes.Requested(Registration.Provider, access ?? SupportedAccess));
    }

    public Challenge ReadChallenge(HttpResponseMessage result, IEnumerable<string> expectedScopes)
    {
        Assert.Equal(HttpStatusCode.Redirect, result.StatusCode);
        var correlation = Assert.Single(result.Headers.GetValues(HeaderNames.SetCookie).Select(value => SetCookieHeaderValue.Parse(value)),
            cookie => cookie.Name.StartsWith("__Secure-TaylorOs-account-", StringComparison.Ordinal));
        Assert.True(correlation.Secure && correlation.HttpOnly);
        Assert.Equal(Microsoft.Net.Http.Headers.SameSiteMode.Lax, correlation.SameSite);
        Assert.Equal("no-store", result.Headers.CacheControl?.ToString());
        Assert.Equal("no-referrer", Assert.Single(result.Headers.GetValues("Referrer-Policy")));
        var location = Assert.IsType<Uri>(result.Headers.Location);
        var query = QueryHelpers.ParseQuery(location.Query);
        Assert.Equal(Registration.Provider.AuthorizationEndpoint, location.GetLeftPart(UriPartial.Path));
        Assert.Equal(Registration.CallbackUrl, query["redirect_uri"].ToString());
        Assert.Equal("S256", query["code_challenge_method"].ToString());
        Assert.Equal("code", query["response_type"].ToString());
        Assert.Equal(expectedScopes.Order(), query["scope"].ToString().Split(' ').Order());
        // The host sends each provider registration's extra authorization parameters.
        if (Registration.ProviderId == "google")
        {
            Assert.Equal(("offline", "consent select_account"), (query["access_type"].ToString(), query["prompt"].ToString()));
        }
        else if (Registration.ProviderId == "graph")
        {
            Assert.Equal("select_account", query["prompt"].ToString());
            Assert.False(query.ContainsKey("access_type"));
        }
        Assert.False(query.ContainsKey("client_secret"));
        return new Challenge(Registration.CallbackPath, query["state"].ToString(), query["code_challenge"].ToString());
    }

    public string Authorize(Challenge challenge, ProviderAccountKey mailbox, string code, string? scope = null)
    {
        Provider.Authorize(code, mailbox, challenge.PkceChallenge, scope);
        return challenge.CallbackUrl(code);
    }

    public ValueTask DisposeAsync() => app.DisposeAsync();

    internal sealed record Challenge(string Path, string State, string PkceChallenge)
    {
        public string CallbackUrl(string code, string? state = null) =>
            QueryHelpers.AddQueryString(Path, new Dictionary<string, string?> { ["state"] = state ?? State, ["code"] = code });
    }

    internal sealed record BrowserSession(Guid OwnerId, string SessionId, string AntiforgeryToken);
}

internal sealed class Browser(HttpClient client) : IDisposable
{
    private readonly Dictionary<string, string> _cookies = [];
    public ConnectedAccountTestHost.BrowserSession Session { get; set; } = null!;

    public async Task<ConnectedAccountTestHost.BrowserSession> ReadSessionAsync()
    {
        using var response = await SendAsync(HttpMethod.Get, "/test/session");
        response.EnsureSuccessStatusCode();
        return Assert.IsType<ConnectedAccountTestHost.BrowserSession>(
            await response.Content.ReadFromJsonAsync<ConnectedAccountTestHost.BrowserSession>());
    }

    public Task<HttpResponseMessage> PostAsync(string path, bool includeAntiforgery = true, string host = "accounts.example.test",
        ConnectedAccountAccess access = default) =>
        SendAsync(HttpMethod.Post, path, includeAntiforgery
            ? new FormUrlEncodedContent([new("__RequestVerificationToken", Session.AntiforgeryToken),
                .. access.Ids.Select(area => KeyValuePair.Create("access", area))]) : null, host);

    public async Task<string?> CallbackAsync(string path, string host = "accounts.example.test", bool includeCorrelation = true)
    {
        using var response = await SendAsync(HttpMethod.Get, path, host: host, includeCorrelation: includeCorrelation);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        Assert.DoesNotContain(response.Headers.TryGetValues(HeaderNames.SetCookie, out var values) ? values : [],
            value => value.StartsWith(".AspNetCore.Cookies=", StringComparison.Ordinal));
        return response.Headers.Location?.OriginalString;
    }

    public void CopyCorrelationTo(Browser target)
    {
        foreach (var cookie in _cookies.Where(c => IsCorrelation(c.Key)))
        {
            target._cookies[cookie.Key] = cookie.Value;
        }
    }

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? body = null,
        string host = "accounts.example.test", bool includeCorrelation = true)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body };
        request.Headers.Host = host;
        request.Headers.TryAddWithoutValidation(HeaderNames.Cookie, string.Join("; ", _cookies
            .Where(c => includeCorrelation || !IsCorrelation(c.Key)).Select(c => $"{c.Key}={c.Value}")));
        var response = await client.SendAsync(request);
        if (response.Headers.TryGetValues(HeaderNames.SetCookie, out var values))
        {
            foreach (var cookie in SetCookieHeaderValue.ParseList(values.ToArray()))
            {
                var name = cookie.Name.ToString();
                if (cookie.Value.HasValue && cookie.Value.Length > 0)
                    _cookies[name] = cookie.Value.ToString();
                else
                    _cookies.Remove(name);
            }
        }
        return response;
    }

    private static bool IsCorrelation(string name) => name.StartsWith("__Secure-TaylorOs-account-", StringComparison.Ordinal);
    public void Dispose() => client.Dispose();
}

/// <summary>A substitute connected-account store for each owner, as each user's scope would resolve it.</summary>
internal sealed class OwnerStores
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, IProviderAccountStore> _stores = new();

    public IProviderAccountStore this[Guid owner] => _stores.GetOrAdd(owner, _ => Substitute.For<IProviderAccountStore>());

    public IEnumerable<NSubstitute.Core.ICall> ReceivedCalls() => _stores.Values.SelectMany(store => store.ReceivedCalls());

    public IProviderAccountStore For(Guid owner) => this[owner];

    public static implicit operator Func<Guid, IProviderAccountStore>(OwnerStores stores) => stores.For;
}
