using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using TayOs.Components;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

public sealed class ConnectedAccountTests
{
    private const string Origin = "https://accounts.example.test";

    [Fact]
    public void InvalidSettingsDisableOnlyThatProviderWithoutLoggingValues()
    {
        Assert.Empty(Settings().Diagnostics);
        var mixed = Settings(
            ("GRAPH_CLIENT_ID", "invalid-secret-value"), ("GRAPH_AUTHORITY", "https://unexpected.example/common"),
            ("GOOGLE_CLIENT_ID", "synthetic.apps.googleusercontent.com"), ("GOOGLE_CLIENT_SECRET", "synthetic-secret"),
            ("TAYOS_CONNECTED_ACCOUNTS_ORIGIN", Origin));

        Assert.Equal("google", Assert.Single(mixed.Enabled).Provider);
        var warning = Assert.Single(mixed.Diagnostics);
        Assert.Contains("GRAPH_CLIENT_ID", warning);
        Assert.Contains("GRAPH_CLIENT_SECRET", warning);
        Assert.Contains("GRAPH_AUTHORITY", warning);
        Assert.DoesNotContain("invalid-secret-value", warning);
        Assert.DoesNotContain("unexpected.example", warning);
        var badOrigin = Settings(("GOOGLE_CLIENT_ID", "synthetic.apps.googleusercontent.com"), ("GOOGLE_CLIENT_SECRET", "test"),
            ("TAYOS_CONNECTED_ACCOUNTS_ORIGIN", Origin + "/path"));
        Assert.Empty(badOrigin.Enabled);
        Assert.Contains("TAYOS_CONNECTED_ACCOUNTS_ORIGIN", Assert.Single(badOrigin.Diagnostics));
    }

    [Fact]
    public async Task ProviderAdapterPostsPkceAndAuthenticatesOnlyTheUserInfoRequest()
    {
        var adapter = new OAuthEmailProvider();
        const string tokenUrl = "https://provider.invalid/token";
        const string userInfoUrl = "https://provider.invalid/userinfo";
        const string callback = Origin + "/auth/accounts/graph/callback";
        using var client = new HttpClient(new StubTransport(async (request, ct) =>
        {
            if (request.RequestUri?.AbsoluteUri == tokenUrl)
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Null(request.Headers.Authorization);
                var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct));
                Assert.Equal(callback, form["redirect_uri"].ToString());
                Assert.Equal("authorization_code", form["grant_type"].ToString());
                Assert.Equal("synthetic-secret", form["client_secret"].ToString());
                Assert.Equal("synthetic-verifier", form[OAuthConstants.CodeVerifierKey].ToString());
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"synthetic-access","refresh_token":"synthetic-refresh","token_type":"Bearer","expires_in":3600}""")
                };
            }

            Assert.Equal(userInfoUrl, request.RequestUri?.AbsoluteUri);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("synthetic-access", request.Headers.Authorization?.Parameter);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"sub":"stable-subject","email":"display@example.test"}""")
            };
        }));
        var owner = Guid.NewGuid();
        var properties = new AuthenticationProperties();
        properties.Items[OAuthConstants.CodeVerifierKey] = "synthetic-verifier";
        using var tokens = await adapter.ExchangeAsync(owner, client,
            new OAuthOptions { ClientId = "synthetic-client", ClientSecret = "synthetic-secret", TokenEndpoint = tokenUrl },
            new OAuthCodeExchangeContext(properties, "synthetic-code", callback), default);
        Assert.Null(tokens.Error);
        Assert.Equal("synthetic-refresh", tokens.RefreshToken);
        Assert.Equal("3600", tokens.ExpiresIn);
        var account = await adapter.GetAccountAsync(owner, client, userInfoUrl, tokens.AccessToken!, default);
        Assert.Equal(new ProviderAccount("stable-subject", "display@example.test"), account);
    }

    [Theory]
    [InlineData("graph")]
    [InlineData("google")]
    public async Task HostedFlowScopesIdentityAndTokensAndInvalidatesOnlyOwnPreviews(string provider)
    {
        await using var test = await TestHost.StartAsync(provider);
        using var alice = await test.SignInAsync(test.Alice);
        using var bob = await test.SignInAsync(test.Bob);
        var fake = test.Provider;
        var mailbox = fake.Seed(test.Alice, "subject-a", "same-label@example.test", new EmailMessage("msg-1", "Alice sample", "Inbox"));
        var otherMailbox = fake.Seed(test.Alice, "subject-b", "same-label@example.test");
        var bobsMailbox = fake.Seed(test.Bob, "subject-a", "same-label@example.test", new EmailMessage("msg-1", "Bob sample", "Inbox"));
        var connect = $"/auth/accounts/{provider}/connect";

        await test.CompleteAsync(alice, connect, mailbox, "alice", "connected");
        await test.CompleteAsync(alice, connect, otherMailbox, "alice-other", "connected");
        await test.CompleteAsync(bob, connect, bobsMailbox, "bob", "connected");
        await test.CompleteAsync(alice, connect, mailbox, "duplicate", "already-connected");

        var first = await test.FindAsync(test.Alice, "subject-a");
        var second = await test.FindAsync(test.Alice, "subject-b");
        var bobs = await test.FindAsync(test.Bob, "subject-a");
        Assert.NotEqual(first.ConnectionId, second.ConnectionId);
        Assert.NotEqual(first.ConnectionId, bobs.ConnectionId);
        Assert.DoesNotContain("synthetic-access-alice", Encoding.UTF8.GetString(first.ProtectedTokens), StringComparison.Ordinal);
        var protector = test.Store.TokenProtector(test.Alice, provider, "subject-a");
        var tokens = JsonSerializer.Deserialize<DelegatedTokens>(protector.Unprotect(first.ProtectedTokens));
        Assert.Equal("synthetic-access-alice", tokens?.AccessToken);
        Assert.Equal("synthetic-refresh-alice", tokens?.RefreshToken);
        Assert.Throws<CryptographicException>(() =>
            test.Store.TokenProtector(test.Bob, provider, "subject-a").Unprotect(first.ProtectedTokens));
        Assert.Throws<CryptographicException>(() =>
            test.Store.TokenProtector(test.Alice, provider, "subject-b").Unprotect(first.ProtectedTokens));

        var preview = await test.SeedPreviewAsync(test.Alice, first.ConnectionId);
        var otherPreview = await test.SeedPreviewAsync(test.Alice, second.ConnectionId);
        var bobsPreview = await test.SeedPreviewAsync(test.Bob, bobs.ConnectionId);
        var reconnect = $"/auth/accounts/{provider}/reconnect/{first.ConnectionId}";
        using (var denied = await bob.PostAsync(reconnect))
        {
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        }
        await test.CompleteAsync(alice, reconnect, otherMailbox, "wrong-same-label", "account-mismatch");
        Assert.Equal(first.ProtectedTokens, (await test.FindAsync(test.Alice, "subject-a")).ProtectedTokens);
        Assert.True(await test.HasPreviewAsync(test.Alice, preview));

        foreach (var failure in Enum.GetValues<EmailProviderFailure>())
        {
            fake.SetFailure(mailbox, failure);
            var error = await Assert.ThrowsAsync<EmailProviderException>(() => fake.ListMessagesAsync(mailbox, default));
            Assert.Equal(failure, error.Failure);
            await test.CompleteAsync(alice, reconnect, mailbox, $"failure-{failure}", "failed");
            Assert.True(await test.HasPreviewAsync(test.Alice, preview));
        }
        fake.SetFailure(mailbox, null);

        var stale = await test.BeginAsync(alice, reconnect);
        await test.CompleteAsync(alice, reconnect, mailbox, "refresh", "reconnected");
        await test.CallbackAsync(alice, stale, mailbox, "stale", "connection-changed");
        var updated = await test.FindAsync(test.Alice, "subject-a");
        Assert.Equal(first.ConnectionId, updated.ConnectionId);
        Assert.Equal("synthetic-refresh-refresh",
            JsonSerializer.Deserialize<DelegatedTokens>(protector.Unprotect(updated.ProtectedTokens))?.RefreshToken);
        Assert.False(await test.HasPreviewAsync(test.Alice, preview));
        Assert.True(await test.HasPreviewAsync(test.Alice, otherPreview));
        Assert.True(await test.HasPreviewAsync(test.Bob, bobsPreview));
        var queue = new PostgresJobQueue(test.Factory, test.Contexts, Options.Create(new JobRunnerOptions()), new JobSignals());
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.EnqueueAsync(test.Alice,
            new TabWorkRequest("stale-preview", "mail", "confirm", Kind: JobKind.ApplyCleanupPlan, PreviewJobId: preview.Job),
            replaySafe: true, default));

        await test.SeedPreviewAsync(test.Alice, first.ConnectionId);
        var calls = fake.ExchangeAttempts;
        using (var denied = await bob.PostAsync($"/auth/accounts/remove/{first.ConnectionId}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        }
        using (var removed = await alice.PostAsync($"/auth/accounts/remove/{first.ConnectionId}"))
        {
            Assert.Equal($"/?accounts=removed-{provider}", removed.Headers.Location?.OriginalString);
        }
        await using var db = test.Contexts.CreateDbContext(test.Alice);
        Assert.False(await db.ConnectedAccounts.AnyAsync(a => a.ConnectionId == first.ConnectionId));
        Assert.False(await db.MailboxAccounts.AnyAsync(a => a.Alias == first.ConnectionId));
        Assert.False(await db.PreparedMailboxOperations.AnyAsync(a => a.MailboxAlias == first.ConnectionId));
        Assert.False(await db.Jobs.AnyAsync(a => a.ConnectionAlias == first.ConnectionId));
        Assert.True(await test.HasPreviewAsync(test.Bob, bobsPreview));
        Assert.Equal(calls, fake.ExchangeAttempts);
        Assert.Empty(fake.AttemptedWrites);
        Assert.Equal("Alice sample", Assert.Single(await fake.ListMessagesAsync(mailbox, default)).Subject);
        Assert.Equal("Bob sample", Assert.Single(await fake.ListMessagesAsync(bobsMailbox, default)).Subject);

        await using var component = new BunitContext();
        component.Services.AddSingleton(test.Store);
        component.Services.AddSingleton(test.Settings);
        component.Services.AddSingleton<AntiforgeryStateProvider, StubAntiforgeryState>();
        component.Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        component.AddAuthorization().SetAuthorized("Alice").SetClaims(new Claim(OwnerIdentity.ClaimType, test.Alice.ToString()));
        var tab = component.Render<AccountsTab>(parameters => parameters.Add(t => t.Outcome, $"removed-{provider}"));
        tab.WaitForAssertion(() =>
        {
            Assert.NotNull(tab.Find($"form[action='{connect}']"));
            Assert.Single(tab.FindAll($"form[action^='/auth/accounts/{provider}/reconnect']"));
            Assert.Equal(3, tab.FindAll("input[name='__RequestVerificationToken']").Count);
            Assert.Contains("revoke consent", tab.Find("[role=status]").TextContent, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task RejectsWrongOriginMissingCorrelationTamperedStateAndChangedSessionBeforeExchange()
    {
        await using var test = await TestHost.StartAsync("google");
        using var alice = await test.SignInAsync(test.Alice);
        using var otherSession = await test.SignInAsync(test.Alice);
        var mailbox = test.Provider.Seed(test.Alice, "synthetic-subject", "synthetic mailbox");
        const string connect = "/auth/accounts/google/connect";
        using (var disabled = await alice.PostAsync("/auth/accounts/graph/connect"))
        {
            Assert.Equal(HttpStatusCode.NotFound, disabled.StatusCode);
        }
        using (var xsrf = await alice.PostAsync(connect, includeAntiforgery: false))
        {
            Assert.Equal(HttpStatusCode.BadRequest, xsrf.StatusCode);
        }

        var start = await test.BeginAsync(alice, connect);
        var (path, state, _) = start;
        var goodCallback = QueryHelpers.AddQueryString(path, new Dictionary<string, string?> { ["state"] = state, ["code"] = "unused" });
        var tampered = QueryHelpers.AddQueryString(path, new Dictionary<string, string?> { ["state"] = "tampered", ["code"] = "unused" });
        Assert.Equal("/?accounts=failed", await alice.CallbackAsync(goodCallback, host: "wrong.example.test"));
        Assert.Equal("/?accounts=failed", await alice.CallbackAsync(tampered));
        Assert.Equal("/?accounts=failed", await alice.CallbackAsync(goodCallback, includeCorrelation: false));
        alice.CopyCorrelationTo(otherSession);
        Assert.Equal("/?accounts=failed", await otherSession.CallbackAsync(goodCallback));
        Assert.Equal(0, test.Provider.ExchangeAttempts);
        await test.CallbackAsync(alice, start, mailbox, "partial-grant", "failed", scope: "openid email");
        Assert.Empty(await test.Store.ListAsync(test.Alice, default));
    }

    private static ConnectedAccountSettings Settings(params (string Name, string Value)[] variables)
    {
        var environment = variables.ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal);
        return new ConnectedAccountSettings(environment.GetValueOrDefault);
    }

    private sealed class TestHost(PostgresTestDatabase database, WebApplication app, ConnectedAccountRegistration registration) : IAsyncDisposable
    {
        public Guid Alice { get; } = Guid.NewGuid();
        public Guid Bob { get; } = Guid.NewGuid();
        public FakeEmailProvider Provider => (FakeEmailProvider)app.Services.GetRequiredKeyedService<IEmailProvider>(registration.Provider);
        public ConnectedAccountStore Store => app.Services.GetRequiredService<ConnectedAccountStore>();
        public ConnectedAccountSettings Settings => app.Services.GetRequiredService<ConnectedAccountSettings>();
        public OwnerScopedDbContextFactory Contexts => app.Services.GetRequiredService<OwnerScopedDbContextFactory>();
        public IDbContextFactory<TayOsDbContext> Factory => app.Services.GetRequiredService<IDbContextFactory<TayOsDbContext>>();

        public static async Task<TestHost> StartAsync(string provider)
        {
            var database = await PostgresTestDatabase.CreateAsync();
            var settings = provider == "graph"
                ? ConnectedAccountTests.Settings(("TAYOS_CONNECTED_ACCOUNTS_ORIGIN", Origin), ("GRAPH_CLIENT_ID", "5fbae74a-af4a-4a65-a481-941aaf461bf8"),
                    ("GRAPH_AUTHORITY", "https://login.microsoftonline.com/common"), ("GRAPH_CLIENT_SECRET", "synthetic"))
                : ConnectedAccountTests.Settings(("TAYOS_CONNECTED_ACCOUNTS_ORIGIN", Origin), ("GOOGLE_CLIENT_ID", "synthetic.apps.googleusercontent.com"),
                    ("GOOGLE_CLIENT_SECRET", "synthetic"));

            var registration = Assert.Single(settings.Enabled);
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddOptions<CircuitOptions>();
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddSingleton<OwnerSessions>();
            builder.Services.AddSingleton(database.CreateContextFactory());
            builder.Services.AddSingleton<OwnerScopedDbContextFactory>();
            builder.Services.AddSingleton<JobSignals>();
            builder.Services.AddSingleton<IDataProtectionProvider, EphemeralDataProtectionProvider>();
            builder.Services.AddKeyedSingleton<IEmailProvider, FakeEmailProvider>(provider);
            builder.Services.AddAuthentication(OidcSignIn.CookieScheme).AddCookie();
            builder.Services.AddOptions<CookieAuthenticationOptions>(OidcSignIn.CookieScheme)
                .Configure<OwnerSessions>((options, sessions) => options.SessionStore = sessions);
            builder.Services.AddAuthorizationBuilder().AddPolicy(OwnerIdentity.Policy,
                policy => policy.RequireAuthenticatedUser().RequireAssertion(c => OwnerIdentity.GetOwnerId(c.User) is not null));
            builder.Services.AddAntiforgery();
            ConnectedAccountOAuth.AddConnectedAccounts(builder.Services, settings);

            var app = builder.Build();
            var test = new TestHost(database, app, registration);
            try
            {
                await using var db = test.Factory.CreateDbContext();
                await db.Database.MigrateAsync();
                foreach (var owner in new[] { test.Alice, test.Bob })
                {
                    await using var scoped = test.Contexts.CreateDbContext(owner);
                    scoped.Owners.Add(new OwnerRecord { Id = owner, CreatedAtUtc = DateTimeOffset.UtcNow });
                    await scoped.SaveChangesAsync();
                }

                // Only a loopback test listener; simulate the hosted HTTPS origin without trusting a test CA.
                app.Use((HttpContext context, RequestDelegate next) =>
                {
                    context.Request.Scheme = "https";
                    return next(context);
                });
                app.UseAuthentication();
                app.UseAuthorization();
                app.UseAntiforgery();
                ConnectedAccountOAuth.MapConnectedAccounts(app);
                app.MapGet("/test/sign-in/{owner:guid}", async (Guid owner, HttpContext context) =>
                {
                    var identity = new ClaimsIdentity([new Claim(OwnerIdentity.ClaimType, owner.ToString())], OidcSignIn.CookieScheme);
                    await context.SignInAsync(new ClaimsPrincipal(identity));
                });
                app.MapGet("/test/form", (HttpContext context, IAntiforgery antiforgery) =>
                    antiforgery.GetAndStoreTokens(context).RequestToken).RequireAuthorization(OwnerIdentity.Policy);
                await app.StartAsync();
                return test;
            }
            catch
            {
                await test.DisposeAsync();
                throw;
            }
        }

        public async Task<Browser> SignInAsync(Guid owner)
        {
            var browser = new Browser(new Uri(app.Urls.Single()));
            using var signedIn = await browser.SendAsync(HttpMethod.Get, $"/test/sign-in/{owner}");
            signedIn.EnsureSuccessStatusCode();
            using var token = await browser.SendAsync(HttpMethod.Get, "/test/form");
            token.EnsureSuccessStatusCode();
            browser.AntiforgeryToken = await token.Content.ReadAsStringAsync();
            return browser;
        }

        public async Task<Challenge> BeginAsync(Browser browser, string path)
        {
            using var result = await browser.PostAsync(path);
            Assert.Equal(HttpStatusCode.Redirect, result.StatusCode);
            Assert.Contains(result.Headers.GetValues(HeaderNames.SetCookie), value =>
                value.Contains("__Secure-TaylorOs-account-", StringComparison.Ordinal)
                && value.Contains("secure", StringComparison.OrdinalIgnoreCase)
                && value.Contains("httponly", StringComparison.OrdinalIgnoreCase));
            var location = result.Headers.Location!;
            var query = QueryHelpers.ParseQuery(location.Query);
            Assert.Equal(registration.AuthorizationEndpoint, location.GetLeftPart(UriPartial.Path));
            Assert.Equal(registration.CallbackUrl, query["redirect_uri"].ToString());
            Assert.Equal("S256", query["code_challenge_method"].ToString());
            Assert.Equal("code", query["response_type"].ToString());
            Assert.Equal(registration.Scopes.Order(), query["scope"].ToString().Split(' ').Order());
            if (registration.Provider == "google")
            {
                Assert.Equal("offline", query["access_type"].ToString());
            }
            Assert.False(query.ContainsKey("client_secret"));
            return new Challenge(registration.CallbackPath, query["state"].ToString(), query["code_challenge"].ToString());
        }

        public async Task CallbackAsync(Browser browser, Challenge challenge, EmailMailbox mailbox, string code, string outcome, string? scope = null)
        {
            Provider.Authorize(code, mailbox, challenge.PkceChallenge, scope);
            var url = QueryHelpers.AddQueryString(challenge.Path, new Dictionary<string, string?> { ["state"] = challenge.State, ["code"] = code });
            Assert.Equal($"/?accounts={outcome}", await browser.CallbackAsync(url));
        }

        public async Task CompleteAsync(Browser browser, string path, EmailMailbox mailbox, string code, string outcome) =>
            await CallbackAsync(browser, await BeginAsync(browser, path), mailbox, code, outcome);

        public async Task<ConnectedAccount> FindAsync(Guid owner, string subject)
        {
            await using var context = Contexts.CreateDbContext(owner);
            return await context.ConnectedAccounts.SingleAsync(a => a.ProviderAccountId == subject);
        }

        public async Task<(Guid Job, string Prepared)> SeedPreviewAsync(Guid owner, string id)
        {
            await using var context = Contexts.CreateDbContext(owner);
            var now = DateTimeOffset.UtcNow;
            var job = Guid.NewGuid();
            var prepared = Guid.NewGuid().ToString("N");
            context.Jobs.Add(new Job
            {
                Id = job, ExecutionId = job, OwnerId = owner, ConnectionAlias = id, Lane = id,
                Kind = JobKind.BuildCleanupPreview, IdempotencyKey = prepared, Status = WorkItemStatus.Completed,
                Payload = "{}", CreatedAt = now, AvailableAt = now, UpdatedAt = now, CompletedAt = now
            });
            context.PreparedMailboxOperations.Add(new PreparedMailboxOperationRecord
            {
                OwnerId = owner, OperationId = prepared, MailboxAlias = id, Type = MailboxOperationType.Review,
                Folder = "Inbox", Summary = "Synthetic preview", Status = PreparedOperationStatus.Prepared,
                CreatedAtUtc = now, ExpiresAtUtc = now.AddMinutes(5)
            });
            await context.SaveChangesAsync();
            return (job, prepared);
        }

        public async Task<bool> HasPreviewAsync(Guid owner, (Guid Job, string Prepared) preview)
        {
            await using var context = Contexts.CreateDbContext(owner);
            var hasJob = await context.Jobs.AnyAsync(j => j.Id == preview.Job);
            var hasPrepared = await context.PreparedMailboxOperations.AnyAsync(o => o.OperationId == preview.Prepared);
            Assert.Equal(hasJob, hasPrepared);
            return hasJob;
        }

        public async ValueTask DisposeAsync()
        {
            await app.DisposeAsync();
            await database.DisposeAsync();
        }
    }

    private sealed record Challenge(string Path, string State, string PkceChallenge);

    private sealed class StubAntiforgeryState : AntiforgeryStateProvider
    {
        public override AntiforgeryRequestToken GetAntiforgeryToken() => new("synthetic-token", "__RequestVerificationToken");
    }

    private sealed class StubTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }

    private sealed class Browser(Uri address) : IDisposable
    {
        private readonly HttpClient _client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
        {
            BaseAddress = address
        };
        private readonly Dictionary<string, string> _cookies = [];
        public string AntiforgeryToken { get; set; } = "";

        public Task<HttpResponseMessage> PostAsync(string path, bool includeAntiforgery = true) =>
            SendAsync(HttpMethod.Post, path, includeAntiforgery
                ? new FormUrlEncodedContent([new("__RequestVerificationToken", AntiforgeryToken)]) : null);

        public async Task<string?> CallbackAsync(string path, string host = "accounts.example.test", bool includeCorrelation = true)
        {
            using var response = await SendAsync(HttpMethod.Get, path, host: host, includeCorrelation: includeCorrelation);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            Assert.False(response.Headers.Contains(HeaderNames.SetCookie)
                && response.Headers.GetValues(HeaderNames.SetCookie).Any(value => value.StartsWith(".AspNetCore.Cookies=", StringComparison.Ordinal)));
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
            var response = await _client.SendAsync(request);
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
        public void Dispose() => _client.Dispose();
    }
}
