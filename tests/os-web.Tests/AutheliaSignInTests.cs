using System.Buffers;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Playwright;
using TayOs.Data;
using TayOs.Jobs;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;
using Xunit.Abstractions;
using Cookie = System.Net.Cookie;

namespace TayOs.Tests;

[Trait("Category", "Integration")]
[Collection(AppHostCollection.Name)]
public sealed partial class AutheliaSignInTests(ITestOutputHelper output)
{
    [Fact]
    public async Task AspireOidcSignInIsolatesUsersAndRejectsAnUntrustedTenant()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var cancellation = timeout.Token;
        using var fixture = new AutheliaFixture();
        var builder = await TestAppHost.CreateBuilderAsync(
            [
                "--TaylorOsTestOidc:Enabled=true",
                "--Authelia:Users:0:Username=alice",
                "--Authelia:Users:0:DisplayName=Alice Fixture",
                $"--Authelia:Users:0:Email={AutheliaFixture.SharedEmail}",
                "--Authelia:Users:1:Username=bob",
                "--Authelia:Users:1:DisplayName=Bob Fixture",
                $"--Authelia:Users:1:Email={AutheliaFixture.SharedEmail}"
            ], cancellation);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Parameters:authelia-password"] = fixture.Password,
            ["Parameters:authelia-client-secret"] = fixture.ClientSecret
        });
        Assert.Contains(builder.Resources, resource => resource.Name == "authelia");
        // The circuit registry and host log when a pause starts and when the paused circuit's state has been stored.
        builder.CreateResourceBuilder(builder.Resources.OfType<IResourceWithEnvironment>().Single(resource => resource.Name == "os-web"))
            .WithEnvironment("Logging__LogLevel__Microsoft.AspNetCore.Components.Server.Circuits", "Debug");
        await using var app = await builder.BuildAsync(cancellation);
        await app.StartAsync(cancellation);
        try
        {
            await app.ResourceNotifications.WaitForResourceHealthyAsync("os-web", cancellation);
            await app.ResourceNotifications.WaitForResourceHealthyAsync("os-web-wrong-issuer", cancellation);
        }
        catch (DistributedApplicationException)
        {
            var logs = app.Services.GetRequiredService<ResourceLoggerService>();
            foreach (var resource in new[] { "authelia", "postgres", "os-web", "os-web-wrong-issuer" })
            {
                await foreach (var batch in logs.GetAllAsync(resource))
                {
                    foreach (var line in batch.TakeLast(25))
                    {
                        output.WriteLine($"{resource}: {line.Content}");
                    }
                }
            }

            throw;
        }

        var web = app.GetEndpoint("os-web", "https");
        var wrongIssuer = app.GetEndpoint("os-web-wrong-issuer", "https");
        var issuer = new UriBuilder(app.GetEndpoint("authelia", "https")) { Host = "127.0.0.1" }.Uri;
        using var anonymous = AutheliaFixture.CreateClient(new CookieContainer());
        // Authelia's health check reads its HTTPS health endpoint, so discovery is served once it reports healthy.
        await app.ResourceNotifications.WaitForResourceHealthyAsync("authelia", cancellation);
        var discovery = await ReadDiscoveryAsync(anonymous, issuer, cancellation);
        Assert.Equal(issuer.GetLeftPart(UriPartial.Authority), discovery.Issuer);
        using (var dashboard = await anonymous.GetAsync(web, cancellation))
        {
            var challengeUrl = Redirect(dashboard, web);
            Assert.Equal("/auth/sign-in", challengeUrl.AbsolutePath);
            using var challenge = await anonymous.GetAsync(challengeUrl, cancellation);
            Assert.Equal(discovery.AuthorizationEndpoint, Redirect(challenge, web).GetLeftPart(UriPartial.Path));
        }

        using (var settings = await anonymous.GetAsync(new Uri(web, "/settings/appearance"), cancellation))
        {
            Assert.Equal("/auth/sign-in", Redirect(settings, web).AbsolutePath);
        }

        using (var negotiate = await anonymous.PostAsync(new Uri(web, "/_blazor/negotiate?negotiateVersion=1"), null, cancellation))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, negotiate.StatusCode);
        }

        var aliceCookies = new CookieContainer();
        using var alice = AutheliaFixture.CreateClient(aliceCookies);
        using var aliceCallback = await SignInAsync(alice, web, fixture, "alice", cancellation);
        Assert.Equal(HttpStatusCode.Redirect, aliceCallback.StatusCode);
        var cookie = Assert.Single(aliceCookies.GetCookies(web).Cast<Cookie>(), item => item.Name == "__Host-TaylorOs");
        Assert.True(cookie.Secure && cookie.HttpOnly);
        Assert.Equal(HttpStatusCode.OK, (await alice.GetAsync(web, cancellation)).StatusCode);

        var options = new DbContextOptionsBuilder<TayOsDbContext>()
            .UseTaylorOsPostgres(await app.GetConnectionStringAsync("taylordb", cancellation)).Options;
        await using var db = new TayOsDbContext(options);
        var users = db.AppUsers.IgnoreQueryFilters().AsNoTracking();
        var aliceUser = await users.SingleAsync(cancellation);
        Assert.Equal(discovery.Issuer, aliceUser.Issuer);
        Assert.Equal(AutheliaFixture.SharedEmail, aliceUser.Email);
        db.SetOwner(aliceUser.OwnerId);
        db.AccountConnections.Add(new AccountConnection
        {
            OwnerId = aliceUser.OwnerId, Alias = "alice-private", Provider = "test", CreatedAtUtc = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(cancellation);

        using var repeat = AutheliaFixture.CreateClient(new CookieContainer());
        using var repeatCallback = await SignInAsync(repeat, web, fixture, "alice", cancellation);
        Assert.Equal(HttpStatusCode.Redirect, repeatCallback.StatusCode);
        Assert.Equal(aliceUser.OwnerId, (await users.SingleAsync(cancellation)).OwnerId);

        var bobCookies = new CookieContainer();
        using var bob = AutheliaFixture.CreateClient(bobCookies);
        using var bobCallback = await SignInAsync(bob, web, fixture, "bob", cancellation);
        Assert.Equal(HttpStatusCode.Redirect, bobCallback.StatusCode);
        var bobUser = await users.SingleAsync(user => user.OwnerId != aliceUser.OwnerId, cancellation);
        Assert.Equal(aliceUser.Issuer, bobUser.Issuer);
        Assert.Equal(aliceUser.Email, bobUser.Email);
        Assert.NotEqual(aliceUser.Subject, bobUser.Subject);
        await using (var bobDb = new TayOsDbContext(options))
        {
            bobDb.SetOwner(bobUser.OwnerId);
            Assert.Empty(await bobDb.AccountConnections.ToListAsync(cancellation));
        }

        await AssertQueueNavigationAsync(web, alice, bob, aliceCookies, aliceUser.OwnerId, options, cancellation);

        using var rejected = AutheliaFixture.CreateClient(new CookieContainer());
        using var rejectedCallback = await SignInAsync(rejected, wrongIssuer, fixture, "alice", cancellation);
        Assert.Equal(HttpStatusCode.Forbidden, rejectedCallback.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await rejected.GetAsync(wrongIssuer, cancellation)).StatusCode);
        Assert.Equal(2, await users.CountAsync(cancellation));

        await AssertAudienceValidationAsync(fixture, discovery);
        var protocol = CreateBlazorProtocol(out var protocolServices);
        using (protocolServices)
        {
            await AssertCircuitOwnershipAsync(fixture, protocol, web, aliceCookies, bobCookies, cancellation);
            await AssertUntrustedOriginsAreRejectedAsync(fixture, protocol, web, alice, aliceCookies, cancellation);
            Assert.True(app.ResourceNotifications.TryGetCurrentState("os-web", out var webState));
            await AssertCircuitResumeOwnershipAsync(fixture, protocol, web, aliceCookies, bobCookies,
                () => app.Services.GetRequiredService<ResourceLoggerService>().WatchAsync(webState!.ResourceId), cancellation);
            await AssertSignOutRevokesSessionAsync(fixture, protocol, web, alice, aliceCookies, repeat, cancellation);
        }
    }

    private static async Task AssertQueueNavigationAsync(Uri web, HttpClient alice, HttpClient bob, CookieContainer aliceCookies,
        Guid ownerId, DbContextOptions<TayOsDbContext> options, CancellationToken cancellation)
    {
        var jobOptions = new DbContextOptionsBuilder<TayOsDbContext>(options).UseModelPlugins([new JobsModel()]).Options;
        await using var jobs = new TayOsDbContext(jobOptions);
        jobs.SetOwner(ownerId);
        var first = AddJob("First fixture job");
        var second = AddJob("Second fixture job");
        await jobs.SaveChangesAsync(cancellation);

        var firstUrl = new Uri(web, $"queue/jobs/{first}");
        var secondUrl = new Uri(web, $"queue/jobs/{second}");
        using var direct = await alice.GetAsync(firstUrl, cancellation);
        Assert.Equal(HttpStatusCode.OK, direct.StatusCode);
        Assert.Contains("First fixture job", await direct.Content.ReadAsStringAsync(cancellation));
        using var inaccessible = await bob.GetAsync(firstUrl, cancellation);
        using var missing = await bob.GetAsync(new Uri(web, $"queue/jobs/{Guid.NewGuid()}"), cancellation);
        // Bob has no jobs, so Queue is hidden for him and both routes show the same unavailable state.
        foreach (var response in new[] { inaccessible, missing })
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(cancellation));
            Assert.Contains("Queue isn't available yet", html);
            Assert.DoesNotContain("First fixture job", html);
        }

        using var unsupported = await alice.GetAsync(new Uri(web, "queue/jobs/not-a-guid"), cancellation);
        Assert.Equal(HttpStatusCode.NotFound, unsupported.StatusCode);
        Assert.Contains("Page not found", await unsupported.Content.ReadAsStringAsync(cancellation));

        var cookie = Assert.Single(aliceCookies.GetCookies(web).Cast<Cookie>(), item => item.Name == "__Host-TaylorOs");
        await AssertQueueHistoryAsync(web, firstUrl, secondUrl, cookie);

        Guid AddJob(string title)
        {
            var id = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            jobs.Set<Job>().Add(new()
            {
                Id = id, ExecutionId = id, OwnerId = ownerId, Kind = new("RoutingFixture"), Lane = "fixture",
                IdempotencyKey = id.ToString(), Payload = JsonSerializer.Serialize(new { Source = "Fixture", Title = title }),
                Status = WorkItemStatus.Completed, Attempts = 1, Progress = 100, Message = "Saved result.",
                CreatedAt = now, UpdatedAt = now, AvailableAt = now, CompletedAt = now
            });
            return id;
        }
    }

    private static async Task AssertQueueHistoryAsync(Uri web, Uri first, Uri second, Cookie cookie)
    {
        if (BrowserTheoryAttribute.Executable is not { } executable)
        {
            Assert.True(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI")), "Chromium is required in CI.");
            return;
        }
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = executable });
        var page = await browser.NewPageAsync(new()
        {
            IgnoreHTTPSErrors = true, ViewportSize = new() { Width = 390, Height = 844 }
        });
        await page.Context.AddCookiesAsync([new Microsoft.Playwright.Cookie
        {
            Name = cookie.Name, Value = cookie.Value, Url = web.AbsoluteUri, HttpOnly = true, Secure = true
        }]);
        var queue = new Uri(web, "queue").AbsoluteUri;
        await page.GotoAsync(first.AbsoluteUri);
        await page.ReloadAsync();
        await ExpectDetail("First fixture job");
        await page.GetByRole(AriaRole.Button, new() { Name = "Back to jobs" }).ClickAsync();
        await page.WaitForURLAsync(queue);
        await page.Locator(".job-row").Filter(new() { HasText = "Second fixture job" }).ClickAsync();
        await page.WaitForURLAsync(second.AbsoluteUri);
        await ExpectDetail("Second fixture job");
        await page.GoBackAsync();
        await page.WaitForURLAsync(queue);
        await Assertions.Expect(page.Locator("[data-state=no-selection]")).ToBeAttachedAsync();
        await page.GoBackAsync();
        await page.WaitForURLAsync(first.AbsoluteUri);
        await ExpectDetail("First fixture job");
        await page.GoForwardAsync();
        await page.WaitForURLAsync(queue);
        await page.GoForwardAsync();
        await page.WaitForURLAsync(second.AbsoluteUri);
        await ExpectDetail("Second fixture job");

        Task ExpectDetail(string title) => Assertions.Expect(page.Locator(".pane-detail h3")).ToHaveTextAsync(title);
    }

    private static async Task AssertUntrustedOriginsAreRejectedAsync(AutheliaFixture fixture, IHubProtocol protocol, Uri web,
        HttpClient alice, CookieContainer aliceCookies, CancellationToken cancellation)
    {
        // A same-site sibling (different port on the same host) still receives Alice's Lax cookie.
        var sibling = new UriBuilder(web) { Port = web.Port == 1 ? 2 : 1, Path = "" }.Uri.GetLeftPart(UriPartial.Authority);
        var socket = new ClientWebSocket();
        socket.Options.Cookies = aliceCookies;
        socket.Options.SetRequestHeader("Origin", sibling);
        socket.Options.CollectHttpResponseDetails = true;
        using (socket)
        {
            await Assert.ThrowsAsync<WebSocketException>(() =>
                socket.ConnectAsync(new UriBuilder(web) { Scheme = "wss", Path = "/_blazor" }.Uri, cancellation));
            Assert.Equal(HttpStatusCode.Forbidden, socket.HttpStatusCode);
        }

        foreach (var origin in new[] { sibling, "null" })
        {
            using var negotiate = new HttpRequestMessage(HttpMethod.Post, new Uri(web, "/_blazor/negotiate?negotiateVersion=1"));
            negotiate.Headers.Add("Origin", origin);
            using var response = await alice.SendAsync(negotiate, cancellation);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        // The dashboard's own origin still works for the same signed-in browser.
        using var trusted = await OpenCircuitSocketAsync(fixture, protocol, web, aliceCookies, cancellation,
            origin: web.GetLeftPart(UriPartial.Authority));
        Assert.False(string.IsNullOrWhiteSpace(await InvokeCircuitAsync<string>(trusted, protocol, "StartCircuit",
            [web.AbsoluteUri, web.AbsoluteUri, "[]", ""], cancellation)));
    }

    private static async Task<HttpResponseMessage> SignInAsync(
        HttpClient client, Uri web, AutheliaFixture fixture, string username, CancellationToken cancellation)
    {
        using var challenge = await client.GetAsync(new Uri(web, "/auth/sign-in"), cancellation);
        var authorize = Redirect(challenge, web);
        using var request = await client.GetAsync(authorize, cancellation);
        var login = Redirect(request, authorize);
        var query = QueryHelpers.ParseQuery(login.Query);
        using var loginResponse = await client.PostAsJsonAsync(new Uri(login, "/api/firstfactor"), new
        {
            username,
            password = fixture.Password,
            flow = query["flow"].ToString(),
            flowID = query["flow_id"].ToString(),
            targetURL = authorize.AbsoluteUri,
            requestMethod = "GET"
        }, cancellation);
        Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
        using var loginBody = JsonDocument.Parse(await loginResponse.Content.ReadAsStringAsync(cancellation));
        Assert.Equal("OK", loginBody.RootElement.GetProperty("status").GetString());
        var continuation = new Uri(login, loginBody.RootElement.GetProperty("data").GetProperty("redirect").GetString()!);
        using var authorized = await client.GetAsync(continuation, cancellation);
        var callback = Redirect(authorized, authorize);
        Assert.Equal(new Uri(web, "/signin-oidc").GetLeftPart(UriPartial.Path), callback.GetLeftPart(UriPartial.Path));
        Assert.True(QueryHelpers.ParseQuery(callback.Query).ContainsKey("code"));
        return await client.GetAsync(callback, cancellation);
    }

    private static Uri Redirect(HttpResponseMessage response, Uri origin)
    {
        Assert.Contains(response.StatusCode, new[] { HttpStatusCode.Redirect, HttpStatusCode.SeeOther });
        return new Uri(origin, response.Headers.Location!);
    }

    private static async Task<OpenIdConnectConfiguration> ReadDiscoveryAsync(HttpClient client, Uri issuer, CancellationToken cancellation)
    {
        using var response = await client.GetAsync(new Uri(issuer, "/.well-known/openid-configuration"), cancellation);
        response.EnsureSuccessStatusCode();
        return OpenIdConnectConfiguration.Create(await response.Content.ReadAsStringAsync(cancellation));
    }

    private static async Task AssertAudienceValidationAsync(AutheliaFixture fixture, OpenIdConnectConfiguration discovery)
    {
        // os-web must reject a correctly signed token issued for another client.
        var key = new RsaSecurityKey(fixture.SigningKey) { KeyId = "test" };
        var options = new OpenIdConnectOptions();
        new OidcSignIn(discovery.Issuer, discovery.Issuer, AutheliaFixture.ClientId, fixture.ClientSecret).Configure(options);
        options.TokenValidationParameters.IssuerSigningKeys = [key];
        var tokens = new JsonWebTokenHandler();
        string IssueFor(string audience) => tokens.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = discovery.Issuer,
            Audience = audience,
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256)
        });
        Assert.True((await tokens.ValidateTokenAsync(IssueFor(AutheliaFixture.ClientId), options.TokenValidationParameters)).IsValid);
        var rejected = await tokens.ValidateTokenAsync(IssueFor("a-different-client"), options.TokenValidationParameters);
        Assert.False(rejected.IsValid);
        Assert.IsType<SecurityTokenInvalidAudienceException>(rejected.Exception);
    }

    private static IHubProtocol CreateBlazorProtocol(out ServiceProvider services)
    {
        var collection = new ServiceCollection();
        collection.AddRazorComponents().AddInteractiveServerComponents();
        services = collection.BuildServiceProvider();
        return Assert.Single(services.GetServices<IHubProtocol>(), p => p.Name == "blazorpack");
    }

    private static async Task AssertCircuitOwnershipAsync(AutheliaFixture fixture, IHubProtocol protocol, Uri web,
        CookieContainer alice, CookieContainer bob, CancellationToken cancellation)
    {
        using var aliceSocket = await OpenCircuitSocketAsync(fixture, protocol, web, alice, cancellation);
        var circuitId = await InvokeCircuitAsync<string>(aliceSocket, protocol, "StartCircuit",
            [web.AbsoluteUri, web.AbsoluteUri, "[]", ""], cancellation);
        Assert.False(string.IsNullOrWhiteSpace(circuitId));

        using var bobSocket = await OpenCircuitSocketAsync(fixture, protocol, web, bob, cancellation);
        Assert.False(await InvokeCircuitAsync<bool>(bobSocket, protocol, "ConnectCircuit", [circuitId], cancellation));
        Assert.False(await InvokeCircuitAsync<bool>(bobSocket, protocol, "ConnectCircuit", [Guid.NewGuid().ToString()], cancellation));
        using var bobClient = AutheliaFixture.CreateClient(bob);
        using var disconnect = await bobClient.PostAsync(new Uri(web, "/_blazor/disconnect"),
            new FormUrlEncodedContent([new("circuitId", circuitId)]), cancellation);
        Assert.Equal(HttpStatusCode.NotFound, disconnect.StatusCode);

        using var aliceReconnect = await OpenCircuitSocketAsync(fixture, protocol, web, alice, cancellation);
        Assert.True(await InvokeCircuitAsync<bool>(aliceReconnect, protocol, "ConnectCircuit", [circuitId], cancellation));
    }

    private static async Task AssertCircuitResumeOwnershipAsync(AutheliaFixture fixture, IHubProtocol protocol, Uri web,
        CookieContainer alice, CookieContainer bob, Func<IAsyncEnumerable<IReadOnlyList<LogLine>>> watchWeb,
        CancellationToken cancellation)
    {
        string paused;
        Task stored;
        using (var aliceSocket = await OpenCircuitSocketAsync(fixture, protocol, web, alice, cancellation))
        {
            paused = await InvokeCircuitAsync<string>(aliceSocket, protocol, "StartCircuit",
                [web.AbsoluteUri, web.AbsoluteUri, "[]", ""], cancellation);
            stored = WaitForPausedStateStoredAsync(watchWeb(), cancellation);
            var pause = Guid.NewGuid().ToString("N");
            await socketSend(aliceSocket, protocol, new InvocationMessage(pause, "PauseCircuit", []), cancellation);

            // The pause request completes and asks to save state in either order. Decline the client-side copy so Blazor
            // keeps the paused state on the server (an "ungraceful" pause).
            var save = await WaitForPauseAsync(aliceSocket, protocol, pause, cancellation);
            Assert.Equal(paused, save.Arguments[0]);
            await socketSend(aliceSocket, protocol, CompletionMessage.WithResult(save.InvocationId!, false), cancellation);

            await aliceSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, cancellation);
        }

        // Blazor stores the declined state on the server before it disposes the paused circuit, so Bob's attempt
        // below runs against stored state rather than racing the store.
        await stored;

        object?[] resume = [paused, web.AbsoluteUri, web.AbsoluteUri, "[]", ""];
        using (var bobSocket = await OpenCircuitSocketAsync(fixture, protocol, web, bob, cancellation))
        {
            Assert.Null(await InvokeCircuitAsync<string>(bobSocket, protocol, "ResumeCircuit", resume, cancellation));
        }

        // Bob's attempt must not have consumed the paused state: Alice can still resume it.
        using var aliceResume = await OpenCircuitSocketAsync(fixture, protocol, web, alice, cancellation);
        var resumed = await InvokeCircuitAsync<string>(aliceResume, protocol, "ResumeCircuit", resume, cancellation);
        Assert.False(string.IsNullOrWhiteSpace(resumed));
        Assert.NotEqual(paused, resumed);

        using var bobSocket2 = await OpenCircuitSocketAsync(fixture, protocol, web, bob, cancellation);
        Assert.False(await InvokeCircuitAsync<bool>(bobSocket2, protocol, "ConnectCircuit", [resumed], cancellation));
        using var aliceReconnect = await OpenCircuitSocketAsync(fixture, protocol, web, alice, cancellation);
        Assert.False(await InvokeCircuitAsync<bool>(aliceReconnect, protocol, "ConnectCircuit", [paused], cancellation));
        Assert.True(await InvokeCircuitAsync<bool>(aliceReconnect, protocol, "ConnectCircuit", [resumed], cancellation));

        static Task socketSend(ClientWebSocket socket, IHubProtocol protocol, HubMessage message, CancellationToken cancellation) =>
            socket.SendAsync(protocol.GetMessageBytes(message), WebSocketMessageType.Binary, true, cancellation).AsTask();
    }

    private static async Task AssertSignOutRevokesSessionAsync(AutheliaFixture fixture, IHubProtocol protocol, Uri web,
        HttpClient alice, CookieContainer aliceCookies, HttpClient otherAliceSession, CancellationToken cancellation)
    {
        // A second open tab shares the browser cookie and has its own live circuit.
        using var otherTab = await OpenCircuitSocketAsync(fixture, protocol, web, aliceCookies, cancellation);
        var circuitId = await InvokeCircuitAsync<string>(otherTab, protocol, "StartCircuit",
            [web.AbsoluteUri, web.AbsoluteUri, "[]", ""], cancellation);
        var stolen = new CookieContainer();
        stolen.Add(web, Assert.Single(aliceCookies.GetCookies(web).Cast<Cookie>(), item => item.Name == "__Host-TaylorOs"));

        var page = await alice.GetStringAsync(new Uri(web, "/settings/appearance"), cancellation);
        var token = System.Text.RegularExpressions.Regex.Match(page,
            "<input[^>]*name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.False(string.IsNullOrEmpty(token));
        using (var signOut = await alice.PostAsync(new Uri(web, "/auth/sign-out"),
            new FormUrlEncodedContent([new("__RequestVerificationToken", WebUtility.HtmlDecode(token))]), cancellation))
        {
            Assert.Equal(HttpStatusCode.Redirect, signOut.StatusCode);
            Assert.Equal("/sign-in", new Uri(web, signOut.Headers.Location!).AbsolutePath);
        }

        await WaitForCloseAsync(otherTab, cancellation);

        // Replaying the pre-sign-out cookie gets nothing: no dashboard, no hub, no reconnect.
        using var replay = AutheliaFixture.CreateClient(stolen);
        using (var dashboard = await replay.GetAsync(web, cancellation))
        {
            Assert.Equal(HttpStatusCode.Redirect, dashboard.StatusCode);
        }

        using (var negotiate = await replay.PostAsync(new Uri(web, "/_blazor/negotiate?negotiateVersion=1"), null, cancellation))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, negotiate.StatusCode);
        }

        await Assert.ThrowsAnyAsync<WebSocketException>(() => OpenCircuitSocketAsync(fixture, protocol, web, stolen, cancellation));
        using (var disconnect = await replay.PostAsync(new Uri(web, "/_blazor/disconnect"),
            new FormUrlEncodedContent([new("circuitId", circuitId)]), cancellation))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, disconnect.StatusCode);
        }

        // Alice's separate sign-in session (another browser) is unaffected.
        Assert.Equal(HttpStatusCode.OK, (await otherAliceSession.GetAsync(web, cancellation)).StatusCode);
    }

    /// <summary>
    /// Waits for os-web to log that a circuit pause started and that the same circuit was then disposed. Blazor persists
    /// a declined pause's state before it disposes the circuit, and logs a failure if persisting throws.
    /// </summary>
    private static async Task WaitForPausedStateStoredAsync(IAsyncEnumerable<IReadOnlyList<LogLine>> logs,
        CancellationToken cancellation)
    {
        string? circuit = null;
        await foreach (var batch in logs.WithCancellation(cancellation))
        {
            foreach (var line in batch)
            {
                var content = line.Content;
                Assert.DoesNotContain("An exception occurred while persisting circuit", content, StringComparison.Ordinal);
                Assert.DoesNotContain("Failed to pause circuit", content, StringComparison.Ordinal);
                if (circuit is null && PauseStarted().Match(content) is { Success: true } started)
                    circuit = started.Groups[1].Value;
                else if (circuit is not null && content.Contains($"Disposing circuit '{circuit}' succeeded.", StringComparison.Ordinal))
                    return;
            }
        }
        throw new InvalidOperationException("os-web stopped logging before the paused circuit was stored.");
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"Pausing circuit with id (\S+) from connection ")]
    private static partial System.Text.RegularExpressions.Regex PauseStarted();

    /// <summary>Reads a pause's completion and its request to save the circuit's state, which arrive in either order.</summary>
    private static async Task<InvocationMessage> WaitForPauseAsync(
        ClientWebSocket socket, IHubProtocol protocol, string pause, CancellationToken cancellation)
    {
        var binder = new CircuitResultBinder(typeof(bool));
        InvocationMessage? save = null;
        var completed = false;
        while (save is null || !completed)
        {
            var frame = new ReadOnlySequence<byte>(await ReceiveMessageAsync(socket, cancellation));
            while (protocol.TryParseMessage(ref frame, binder, out var message))
            {
                if (message is InvocationBindingFailureMessage failure)
                    failure.BindingFailure.Throw();
                if (message is InvocationMessage { Target: "JS.SavePersistedState" } request)
                    save = request;
                if (message is CompletionMessage completion && completion.InvocationId == pause)
                {
                    Assert.Null(completion.Error);
                    Assert.True(Assert.IsType<bool>(completion.Result));
                    completed = true;
                }
            }
        }
        return save;
    }

    private static async Task WaitForCloseAsync(ClientWebSocket socket, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var buffer = new byte[4096];
        try
        {
            while ((await socket.ReceiveAsync(buffer, timeout.Token)).MessageType != WebSocketMessageType.Close)
            {
            }
        }
        catch (WebSocketException)
        {
            // An aborted connection may end without a close frame.
        }
    }

    private static async Task<ClientWebSocket> OpenCircuitSocketAsync(
        AutheliaFixture fixture, IHubProtocol protocol, Uri web, CookieContainer cookies, CancellationToken cancellation,
        string? origin = null)
    {
        var socket = new ClientWebSocket();
        socket.Options.Cookies = cookies;
        if (origin is not null)
        {
            socket.Options.SetRequestHeader("Origin", origin);
        }

        await socket.ConnectAsync(new UriBuilder(web) { Scheme = "wss", Path = "/_blazor" }.Uri, cancellation);
        var handshake = new ArrayBufferWriter<byte>();
        HandshakeProtocol.WriteRequestMessage(new(protocol.Name, protocol.Version), handshake);
        await socket.SendAsync(handshake.WrittenMemory,
            WebSocketMessageType.Text, true, cancellation);
        var frame = new ReadOnlySequence<byte>(await ReceiveMessageAsync(socket, cancellation));
        Assert.True(HandshakeProtocol.TryParseResponseMessage(ref frame, out var response));
        Assert.Null(response!.Error);
        return socket;
    }

    private static async Task<T> InvokeCircuitAsync<T>(ClientWebSocket socket, IHubProtocol protocol, string method,
        object?[] arguments, CancellationToken cancellation)
    {
        var id = Guid.NewGuid().ToString("N");
        var binder = new CircuitResultBinder(typeof(T));
        await socket.SendAsync(protocol.GetMessageBytes(new InvocationMessage(id, method, arguments)),
            WebSocketMessageType.Binary, true, cancellation);
        while (true)
        {
            var frame = new ReadOnlySequence<byte>(await ReceiveMessageAsync(socket, cancellation));
            while (protocol.TryParseMessage(ref frame, binder, out var message))
            {
                if (message is InvocationBindingFailureMessage failure)
                    failure.BindingFailure.Throw();
                if (message is InvocationMessage { Target: "JS.Error" } error)
                    throw new InvalidOperationException($"Circuit reported an error while invoking {method}: {error.Arguments[0]}");
                if (message is CloseMessage close)
                    throw new InvalidOperationException($"Circuit closed while invoking {method}: {close.Error}");
                if (message is CompletionMessage completion && completion.InvocationId == id)
                {
                    Assert.Null(completion.Error);
                    return completion.Result is null ? default! : Assert.IsType<T>(completion.Result);
                }
            }
        }
    }

    private static async Task<byte[]> ReceiveMessageAsync(ClientWebSocket socket, CancellationToken cancellation)
    {
        var buffer = new byte[4096];
        using var stream = new MemoryStream();
        while (true)
        {
            var received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellation);
            if (received.MessageType == WebSocketMessageType.Close)
            {
                throw new InvalidOperationException($"The circuit socket closed: {received.CloseStatusDescription}");
            }

            stream.Write(buffer, 0, received.Count);
            if (received.EndOfMessage)
            {
                return stream.ToArray();
            }
        }
    }

    private sealed class CircuitResultBinder(Type returnType) : IInvocationBinder
    {
        public Type GetReturnType(string invocationId) => returnType;
        public Type GetStreamItemType(string streamId) => throw new NotSupportedException();
        public IReadOnlyList<Type> GetParameterTypes(string methodName) => methodName switch
        {
            "JS.Error" => [typeof(string)],
            "JS.BeginInvokeJS" => [typeof(long), typeof(string), typeof(string), typeof(int), typeof(long), typeof(int)],
            "JS.RenderBatch" => [typeof(long), typeof(byte[])],
            "JS.SavePersistedState" => [typeof(string), typeof(string), typeof(string)],
            "JS.RequestPause" => [],
            _ => throw new InvalidOperationException($"Unexpected circuit message: {methodName}")
        };
    }
}
