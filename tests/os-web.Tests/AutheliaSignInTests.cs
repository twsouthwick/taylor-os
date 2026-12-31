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
public sealed partial class AutheliaSignInTests(AutheliaSignInTests.SignInHost host, ChromiumFixture chromium)
    : IClassFixture<AutheliaSignInTests.SignInHost>, IClassFixture<ChromiumFixture>
{
    private const string SessionCookie = "__Host-TaylorOs";

    [Fact]
    public async Task TheIssuerPublishesDiscoveryForItsLoopbackAuthority()
    {
        // Arrange
        using var timeout = Timeout();
        using var anonymous = AutheliaFixture.CreateClient(new CookieContainer());

        // Act
        var discovery = await ReadDiscoveryAsync(anonymous, host.Issuer, timeout.Token);

        // Assert
        Assert.Equal(host.Issuer.GetLeftPart(UriPartial.Authority), discovery.Issuer);
    }

    [Fact]
    public async Task AnAnonymousDashboardRequestIsChallengedThroughTheIssuer()
    {
        // Arrange
        using var timeout = Timeout();
        using var anonymous = AutheliaFixture.CreateClient(new CookieContainer());

        // Act
        using var dashboard = await anonymous.GetAsync(host.Web, timeout.Token);
        var challengeUrl = Redirect(dashboard, host.Web);
        using var challenge = await anonymous.GetAsync(challengeUrl, timeout.Token);

        // Assert
        Assert.Equal("/auth/sign-in", challengeUrl.AbsolutePath);
        Assert.Equal(host.Discovery.AuthorizationEndpoint, Redirect(challenge, host.Web).GetLeftPart(UriPartial.Path));
    }

    [Fact]
    public async Task AnAnonymousSettingsRequestRedirectsToSignIn()
    {
        // Arrange
        using var timeout = Timeout();
        using var anonymous = AutheliaFixture.CreateClient(new CookieContainer());

        // Act
        using var settings = await anonymous.GetAsync(new Uri(host.Web, "/settings/appearance"), timeout.Token);

        // Assert
        Assert.Equal("/auth/sign-in", Redirect(settings, host.Web).AbsolutePath);
    }

    [Fact]
    public async Task AnAnonymousHubNegotiationIsUnauthorized()
    {
        // Arrange
        using var timeout = Timeout();
        using var anonymous = AutheliaFixture.CreateClient(new CookieContainer());

        // Act
        using var negotiate = await anonymous.PostAsync(new Uri(host.Web, "/_blazor/negotiate?negotiateVersion=1"), null, timeout.Token);

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, negotiate.StatusCode);
    }

    [Fact]
    public async Task SigningInIssuesASecureSessionCookieAndKeepsTheSameOwner()
    {
        // Arrange
        using var timeout = Timeout();
        var cookies = new CookieContainer();
        using var client = AutheliaFixture.CreateClient(cookies);

        // Act
        using var callback = await SignInAsync(client, host.Web, host.Secrets, "alice", timeout.Token);

        // Assert
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        var cookie = Assert.Single(cookies.GetCookies(host.Web).Cast<Cookie>(), item => item.Name == SessionCookie);
        Assert.True(cookie.Secure && cookie.HttpOnly);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(host.Web, timeout.Token)).StatusCode);
        await using var db = new TayOsDbContext(host.Options);
        var users = await db.AppUsers.IgnoreQueryFilters().AsNoTracking()
            .Where(user => user.Subject == host.Alice.User.Subject).ToListAsync(timeout.Token);
        Assert.Equal(host.Alice.User.OwnerId, Assert.Single(users).OwnerId);
    }

    [Fact]
    public async Task TheFirstSignInRecordsTheIssuerAndEmail()
    {
        // Arrange
        using var timeout = Timeout();
        await using var db = new TayOsDbContext(host.Options);

        // Act
        var alice = await db.AppUsers.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(user => user.OwnerId == host.Alice.User.OwnerId, timeout.Token);

        // Assert
        Assert.Equal(host.Discovery.Issuer, alice.Issuer);
        Assert.Equal(AutheliaFixture.SharedEmail, alice.Email);
    }

    [Fact]
    public async Task ASecondUserWithTheSameEmailGetsTheirOwnOwner()
    {
        // Arrange
        using var timeout = Timeout();
        await using var db = new TayOsDbContext(host.Options);

        // Act
        var bob = await db.AppUsers.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(user => user.OwnerId == host.Bob.User.OwnerId, timeout.Token);

        // Assert
        Assert.NotEqual(host.Alice.User.OwnerId, bob.OwnerId);
        Assert.Equal(host.Alice.User.Issuer, bob.Issuer);
        Assert.Equal(host.Alice.User.Email, bob.Email);
        Assert.NotEqual(host.Alice.User.Subject, bob.Subject);
    }

    [Fact]
    public async Task AnotherOwnerCannotSeeAccountConnections()
    {
        // Arrange
        using var timeout = Timeout();
        await using var bobDb = new TayOsDbContext(host.Options);
        bobDb.SetOwner(host.Bob.User.OwnerId);

        // Act
        var connections = await bobDb.AccountConnections.ToListAsync(timeout.Token);

        // Assert
        Assert.Empty(connections);
    }

    [Fact]
    public async Task TheOwnerOpensTheirJobDirectly()
    {
        // Arrange
        using var timeout = Timeout();
        var (first, _) = await host.AddJobsAsync(timeout.Token);

        // Act
        using var direct = await host.Alice.Client.GetAsync(first, timeout.Token);

        // Assert
        Assert.Equal(HttpStatusCode.OK, direct.StatusCode);
        Assert.Contains("First fixture job", await direct.Content.ReadAsStringAsync(timeout.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnotherOwnersJobAndAMissingJobShowTheSameUnavailableState(bool missing)
    {
        // Arrange
        using var timeout = Timeout();
        var (first, _) = await host.AddJobsAsync(timeout.Token);
        var url = missing ? new Uri(host.Web, $"queue/jobs/{Guid.NewGuid()}") : first;

        // Act
        using var response = await host.Bob.Client.GetAsync(url, timeout.Token);

        // Assert
        // Bob has no jobs, so Queue is hidden for him and both routes show the same unavailable state.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(timeout.Token));
        Assert.Contains("Queue isn't available yet", html);
        Assert.DoesNotContain("First fixture job", html);
    }

    [Fact]
    public async Task AJobAddressThatIsNotAnIdIsNotFound()
    {
        // Arrange
        using var timeout = Timeout();
        await host.AddJobsAsync(timeout.Token);

        // Act
        using var unsupported = await host.Alice.Client.GetAsync(new Uri(host.Web, "queue/jobs/not-a-guid"), timeout.Token);

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, unsupported.StatusCode);
        Assert.Contains("Page not found", await unsupported.Content.ReadAsStringAsync(timeout.Token));
    }

    [BrowserTheory]
    [InlineData(390)]
    public async Task AReloadedJobAddressShowsThatJob(int width)
    {
        // Arrange
        using var timeout = Timeout();
        var (first, _) = await host.AddJobsAsync(timeout.Token);
        await using var context = await OpenQueueAsync(width);
        var page = context.Pages.Single();

        // Act
        await page.GotoAsync(first.AbsoluteUri);
        await page.ReloadAsync();

        // Assert
        await ExpectDetailAsync(page, "First fixture job");
    }

    [BrowserTheory]
    [InlineData(390)]
    public async Task OpeningAnotherJobFromTheListShowsItAtItsAddress(int width)
    {
        // Arrange
        using var timeout = Timeout();
        var (first, second) = await host.AddJobsAsync(timeout.Token);
        await using var context = await OpenQueueAsync(width);
        var page = context.Pages.Single();
        await page.GotoAsync(first.AbsoluteUri);
        await ExpectDetailAsync(page, "First fixture job");

        // Act
        await page.GetByRole(AriaRole.Button, new() { Name = "Back to jobs" }).ClickAsync();
        await page.WaitForURLAsync(Queue);
        await page.Locator(".job-row").Filter(new() { HasText = "Second fixture job" }).ClickAsync();
        await page.WaitForURLAsync(second.AbsoluteUri);

        // Assert
        await ExpectDetailAsync(page, "Second fixture job");
    }

    [BrowserTheory]
    [InlineData(390)]
    public async Task BrowserBackFromAJobOpenedFromTheListShowsTheListWithoutASelection(int width)
    {
        // Arrange
        await using var context = await OpenSecondJobFromTheListAsync(width);
        var page = context.Pages.Single();

        // Act
        await page.GoBackAsync();
        await page.WaitForURLAsync(Queue);

        // Assert
        await Assertions.Expect(page.Locator("[data-state=no-selection]")).ToBeAttachedAsync();
    }

    [BrowserTheory]
    [InlineData(390)]
    public async Task BrowserBackPastTheListReturnsToTheFirstJob(int width)
    {
        // Arrange
        await using var context = await OpenSecondJobFromTheListAsync(width);
        var page = context.Pages.Single();
        await page.GoBackAsync();
        await page.WaitForURLAsync(Queue);

        // Act
        await page.GoBackAsync();
        await page.WaitForURLAsync(host.FirstJob!.AbsoluteUri);

        // Assert
        await ExpectDetailAsync(page, "First fixture job");
    }

    [BrowserTheory]
    [InlineData(390)]
    public async Task BrowserForwardReturnsThroughTheListToTheSecondJob(int width)
    {
        // Arrange
        await using var context = await OpenSecondJobFromTheListAsync(width);
        var page = context.Pages.Single();
        await page.GoBackAsync();
        await page.WaitForURLAsync(Queue);
        await page.GoBackAsync();
        await page.WaitForURLAsync(host.FirstJob!.AbsoluteUri);

        // Act
        await page.GoForwardAsync();
        await page.WaitForURLAsync(Queue);
        await page.GoForwardAsync();
        await page.WaitForURLAsync(host.SecondJob!.AbsoluteUri);

        // Assert
        await ExpectDetailAsync(page, "Second fixture job");
    }

    [Fact]
    public async Task ADashboardTrustingAnotherIssuerRejectsTheCallbackWithoutCreatingAUser()
    {
        // Arrange
        using var timeout = Timeout();
        await using var db = new TayOsDbContext(host.Options);
        var users = db.AppUsers.IgnoreQueryFilters().AsNoTracking();
        var before = await users.CountAsync(timeout.Token);
        using var rejected = AutheliaFixture.CreateClient(new CookieContainer());

        // Act
        using var callback = await SignInAsync(rejected, host.WrongIssuer, host.Secrets, "alice", timeout.Token);

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, callback.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await rejected.GetAsync(host.WrongIssuer, timeout.Token)).StatusCode);
        Assert.Equal(before, await users.CountAsync(timeout.Token));
    }

    [Fact]
    public async Task ATokenSignedForThisClientIsValid()
    {
        // Arrange
        var (tokens, parameters, issue) = TokenValidation();

        // Act
        var result = await tokens.ValidateTokenAsync(issue(AutheliaFixture.ClientId), parameters);

        // Assert
        Assert.True(result.IsValid);
    }

    [Fact]
    public async Task ACorrectlySignedTokenForAnotherClientIsRejectedForItsAudience()
    {
        // Arrange
        var (tokens, parameters, issue) = TokenValidation();

        // Act
        var result = await tokens.ValidateTokenAsync(issue("a-different-client"), parameters);

        // Assert
        Assert.False(result.IsValid);
        Assert.IsType<SecurityTokenInvalidAudienceException>(result.Exception);
    }

    [Fact]
    public async Task AnotherOwnerCannotConnectToACircuit()
    {
        // Arrange
        using var timeout = Timeout();
        var circuitId = await StartCircuitAsync(host.Alice.Cookies, timeout.Token);
        using var bobSocket = await OpenCircuitSocketAsync(host.Secrets, host.Protocol, host.Web, host.Bob.Cookies, timeout.Token);

        // Act
        var connected = await InvokeCircuitAsync<bool>(bobSocket, host.Protocol, "ConnectCircuit", [circuitId], timeout.Token);

        // Assert
        Assert.False(connected);
    }

    [Fact]
    public async Task AnUnknownCircuitCannotBeConnected()
    {
        // Arrange
        using var timeout = Timeout();
        using var bobSocket = await OpenCircuitSocketAsync(host.Secrets, host.Protocol, host.Web, host.Bob.Cookies, timeout.Token);

        // Act
        var connected = await InvokeCircuitAsync<bool>(bobSocket, host.Protocol, "ConnectCircuit", [Guid.NewGuid().ToString()],
            timeout.Token);

        // Assert
        Assert.False(connected);
    }

    [Fact]
    public async Task AnotherOwnerCannotDisconnectACircuitThatItsOwnerCanStillReconnect()
    {
        // Arrange
        using var timeout = Timeout();
        var circuitId = await StartCircuitAsync(host.Alice.Cookies, timeout.Token);
        using (var bobSocket = await OpenCircuitSocketAsync(host.Secrets, host.Protocol, host.Web, host.Bob.Cookies, timeout.Token))
            await InvokeCircuitAsync<bool>(bobSocket, host.Protocol, "ConnectCircuit", [circuitId], timeout.Token);

        // Act
        using var disconnect = await host.Bob.Client.PostAsync(new Uri(host.Web, "/_blazor/disconnect"),
            new FormUrlEncodedContent([new("circuitId", circuitId)]), timeout.Token);

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, disconnect.StatusCode);
        using var aliceReconnect = await OpenCircuitSocketAsync(host.Secrets, host.Protocol, host.Web, host.Alice.Cookies, timeout.Token);
        Assert.True(await InvokeCircuitAsync<bool>(aliceReconnect, host.Protocol, "ConnectCircuit", [circuitId], timeout.Token));
    }

    [Fact]
    public async Task ASameSiteSiblingOriginCannotOpenTheCircuitSocket()
    {
        // Arrange
        using var timeout = Timeout();
        var socket = new ClientWebSocket();
        socket.Options.Cookies = host.Alice.Cookies;
        socket.Options.SetRequestHeader("Origin", Sibling());
        socket.Options.CollectHttpResponseDetails = true;
        using var _ = socket;

        // Act
        var error = await Record.ExceptionAsync(() =>
            socket.ConnectAsync(new UriBuilder(host.Web) { Scheme = "wss", Path = "/_blazor" }.Uri, timeout.Token));

        // Assert
        Assert.IsType<WebSocketException>(error);
        Assert.Equal(HttpStatusCode.Forbidden, socket.HttpStatusCode);
    }

    [Theory]
    [InlineData("sibling")]
    [InlineData("null")]
    public async Task HubNegotiationFromAnUntrustedOriginIsForbidden(string origin)
    {
        // Arrange
        using var timeout = Timeout();
        using var negotiate = new HttpRequestMessage(HttpMethod.Post, new Uri(host.Web, "/_blazor/negotiate?negotiateVersion=1"));
        negotiate.Headers.Add("Origin", origin == "sibling" ? Sibling() : origin);

        // Act
        using var response = await host.Alice.Client.SendAsync(negotiate, timeout.Token);

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task TheDashboardsOwnOriginStartsACircuitForTheSignedInBrowser()
    {
        // Arrange
        using var timeout = Timeout();
        using var trusted = await OpenCircuitSocketAsync(host.Secrets, host.Protocol, host.Web, host.Alice.Cookies, timeout.Token,
            origin: host.Web.GetLeftPart(UriPartial.Authority));

        // Act
        var circuitId = await InvokeCircuitAsync<string>(trusted, host.Protocol, "StartCircuit",
            [host.Web.AbsoluteUri, host.Web.AbsoluteUri, "[]", ""], timeout.Token);

        // Assert
        Assert.False(string.IsNullOrWhiteSpace(circuitId));
    }

    [Fact]
    public async Task AnotherOwnerCannotResumeAPausedCircuit()
    {
        // Arrange
        using var timeout = Timeout();
        var paused = await PauseCircuitAsync(timeout.Token);
        using var bobSocket = await OpenCircuitSocketAsync(host.Secrets, host.Protocol, host.Web, host.Bob.Cookies, timeout.Token);

        // Act
        var resumed = await InvokeCircuitAsync<string>(bobSocket, host.Protocol, "ResumeCircuit", Resume(paused), timeout.Token);

        // Assert
        Assert.Null(resumed);
    }

    [Fact]
    public async Task TheOwnerResumesAPausedCircuitUnderANewIdAfterAnotherOwnersAttempt()
    {
        // Arrange
        using var timeout = Timeout();
        var paused = await PauseCircuitAsync(timeout.Token);
        using (var bobSocket = await OpenCircuitSocketAsync(host.Secrets, host.Protocol, host.Web, host.Bob.Cookies, timeout.Token))
            await InvokeCircuitAsync<string>(bobSocket, host.Protocol, "ResumeCircuit", Resume(paused), timeout.Token);
        using var aliceResume = await OpenCircuitSocketAsync(host.Secrets, host.Protocol, host.Web, host.Alice.Cookies, timeout.Token);

        // Act
        var resumed = await InvokeCircuitAsync<string>(aliceResume, host.Protocol, "ResumeCircuit", Resume(paused), timeout.Token);

        // Assert
        // Bob's attempt must not have consumed the paused state.
        Assert.False(string.IsNullOrWhiteSpace(resumed));
        Assert.NotEqual(paused, resumed);
    }

    [Theory]
    [InlineData("bob", "resumed", false)]
    [InlineData("alice", "paused", false)]
    [InlineData("alice", "resumed", true)]
    public async Task OnlyTheOwnerConnectsToAResumedCircuitAndOnlyUnderItsNewId(string who, string circuit, bool expected)
    {
        // Arrange
        using var timeout = Timeout();
        var paused = await PauseCircuitAsync(timeout.Token);
        string resumed;
        using (var aliceResume = await OpenCircuitSocketAsync(host.Secrets, host.Protocol, host.Web, host.Alice.Cookies, timeout.Token))
            resumed = await InvokeCircuitAsync<string>(aliceResume, host.Protocol, "ResumeCircuit", Resume(paused), timeout.Token);
        var cookies = who == "alice" ? host.Alice.Cookies : host.Bob.Cookies;
        using var socket = await OpenCircuitSocketAsync(host.Secrets, host.Protocol, host.Web, cookies, timeout.Token);

        // Act
        var connected = await InvokeCircuitAsync<bool>(socket, host.Protocol, "ConnectCircuit",
            [circuit == "paused" ? paused : resumed], timeout.Token);

        // Assert
        Assert.Equal(expected, connected);
    }

    [Fact]
    public async Task SigningOutClosesTheSessionsOtherTabButLeavesAnotherSignInSessionSignedIn()
    {
        // Arrange
        using var timeout = Timeout();
        using var session = await host.SignInAsync("alice", timeout.Token);
        using var otherSession = await host.SignInAsync("alice", timeout.Token);
        // A second open tab shares the browser cookie and has its own live circuit.
        using var otherTab = await OpenCircuitSocketAsync(host.Secrets, host.Protocol, host.Web, session.Cookies, timeout.Token);
        await InvokeCircuitAsync<string>(otherTab, host.Protocol, "StartCircuit",
            [host.Web.AbsoluteUri, host.Web.AbsoluteUri, "[]", ""], timeout.Token);
        var token = await AntiforgeryTokenAsync(session.Client, timeout.Token);

        // Act
        using var signOut = await session.Client.PostAsync(new Uri(host.Web, "/auth/sign-out"),
            new FormUrlEncodedContent([new("__RequestVerificationToken", token)]), timeout.Token);

        // Assert
        Assert.Equal(HttpStatusCode.Redirect, signOut.StatusCode);
        Assert.Equal("/sign-in", new Uri(host.Web, signOut.Headers.Location!).AbsolutePath);
        await WaitForCloseAsync(otherTab, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, (await otherSession.Client.GetAsync(host.Web, timeout.Token)).StatusCode);
    }

    [Theory]
    [InlineData("dashboard", HttpStatusCode.Redirect)]
    [InlineData("negotiate", HttpStatusCode.Unauthorized)]
    [InlineData("disconnect", HttpStatusCode.Unauthorized)]
    public async Task ACookieReplayedAfterSignOutGetsNothing(string request, HttpStatusCode expected)
    {
        // Arrange
        using var timeout = Timeout();
        var (stolen, circuitId) = await SignedOutCookieAsync(timeout.Token);
        using var replay = AutheliaFixture.CreateClient(stolen);

        // Act
        using var response = request switch
        {
            "dashboard" => await replay.GetAsync(host.Web, timeout.Token),
            "negotiate" => await replay.PostAsync(new Uri(host.Web, "/_blazor/negotiate?negotiateVersion=1"), null, timeout.Token),
            _ => await replay.PostAsync(new Uri(host.Web, "/_blazor/disconnect"),
                new FormUrlEncodedContent([new("circuitId", circuitId)]), timeout.Token),
        };

        // Assert
        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task ACookieReplayedAfterSignOutCannotOpenTheCircuitSocket()
    {
        // Arrange
        using var timeout = Timeout();
        var (stolen, _) = await SignedOutCookieAsync(timeout.Token);

        // Act
        var error = await Record.ExceptionAsync(() => OpenCircuitSocketAsync(host.Secrets, host.Protocol, host.Web, stolen, timeout.Token));

        // Assert
        Assert.IsAssignableFrom<WebSocketException>(error);
    }

    private static CancellationTokenSource Timeout() => new(TimeSpan.FromMinutes(2));

    private string Queue => new Uri(host.Web, "queue").AbsoluteUri;

    private object?[] Resume(string circuitId) => [circuitId, host.Web.AbsoluteUri, host.Web.AbsoluteUri, "[]", ""];

    // A same-site sibling (different port on the same host) still receives Alice's Lax cookie.
    private string Sibling() => new UriBuilder(host.Web) { Port = host.Web.Port == 1 ? 2 : 1, Path = "" }.Uri.GetLeftPart(UriPartial.Authority);

    private (JsonWebTokenHandler Tokens, TokenValidationParameters Parameters, Func<string, string> Issue) TokenValidation()
    {
        // os-web must reject a correctly signed token issued for another client.
        var key = new RsaSecurityKey(host.Secrets.SigningKey) { KeyId = "test" };
        var options = new OpenIdConnectOptions();
        new OidcSignIn(host.Discovery.Issuer, host.Discovery.Issuer, AutheliaFixture.ClientId, host.Secrets.ClientSecret).Configure(options);
        options.TokenValidationParameters.IssuerSigningKeys = [key];
        var tokens = new JsonWebTokenHandler();
        return (tokens, options.TokenValidationParameters, audience => tokens.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = host.Discovery.Issuer,
            Audience = audience,
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256)
        }));
    }

    private async Task<string> StartCircuitAsync(CookieContainer cookies, CancellationToken cancellation)
    {
        using var socket = await OpenCircuitSocketAsync(host.Secrets, host.Protocol, host.Web, cookies, cancellation);
        var circuitId = await InvokeCircuitAsync<string>(socket, host.Protocol, "StartCircuit",
            [host.Web.AbsoluteUri, host.Web.AbsoluteUri, "[]", ""], cancellation);
        Assert.False(string.IsNullOrWhiteSpace(circuitId));
        return circuitId;
    }

    /// <summary>
    /// Starts a circuit for Alice, pauses it and declines the client-side copy of its state, so Blazor keeps the paused state
    /// on the server (an "ungraceful" pause). Returns once os-web has stored that state.
    /// </summary>
    private async Task<string> PauseCircuitAsync(CancellationToken cancellation)
    {
        var protocol = host.Protocol;
        string paused;
        Task stored;
        using (var aliceSocket = await OpenCircuitSocketAsync(host.Secrets, protocol, host.Web, host.Alice.Cookies, cancellation))
        {
            paused = await InvokeCircuitAsync<string>(aliceSocket, protocol, "StartCircuit",
                [host.Web.AbsoluteUri, host.Web.AbsoluteUri, "[]", ""], cancellation);
            stored = await host.WaitForPausedStateStoredAsync(cancellation);
            var pause = Guid.NewGuid().ToString("N");
            await SendAsync(aliceSocket, new InvocationMessage(pause, "PauseCircuit", []));

            // The pause request completes and asks to save state in either order.
            var save = await WaitForPauseAsync(aliceSocket, protocol, pause, cancellation);
            Assert.Equal(paused, save.Arguments[0]);
            await SendAsync(aliceSocket, CompletionMessage.WithResult(save.InvocationId!, false));

            await aliceSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, cancellation);
        }

        // Blazor stores the declined state on the server before it disposes the paused circuit, so later attempts run
        // against stored state rather than racing the store.
        await stored;
        return paused;

        Task SendAsync(ClientWebSocket socket, HubMessage message) =>
            socket.SendAsync(protocol.GetMessageBytes(message), WebSocketMessageType.Binary, true, cancellation).AsTask();
    }

    private async Task<(CookieContainer Stolen, string CircuitId)> SignedOutCookieAsync(CancellationToken cancellation)
    {
        using var session = await host.SignInAsync("alice", cancellation);
        using var tab = await OpenCircuitSocketAsync(host.Secrets, host.Protocol, host.Web, session.Cookies, cancellation);
        var circuitId = await InvokeCircuitAsync<string>(tab, host.Protocol, "StartCircuit",
            [host.Web.AbsoluteUri, host.Web.AbsoluteUri, "[]", ""], cancellation);
        var stolen = new CookieContainer();
        stolen.Add(host.Web, Assert.Single(session.Cookies.GetCookies(host.Web).Cast<Cookie>(), item => item.Name == SessionCookie));
        var token = await AntiforgeryTokenAsync(session.Client, cancellation);
        using var signOut = await session.Client.PostAsync(new Uri(host.Web, "/auth/sign-out"),
            new FormUrlEncodedContent([new("__RequestVerificationToken", token)]), cancellation);
        Assert.Equal(HttpStatusCode.Redirect, signOut.StatusCode);
        await WaitForCloseAsync(tab, cancellation);
        return (stolen, circuitId);
    }

    private async Task<string> AntiforgeryTokenAsync(HttpClient client, CancellationToken cancellation)
    {
        var page = await client.GetStringAsync(new Uri(host.Web, "/settings/appearance"), cancellation);
        var token = System.Text.RegularExpressions.Regex.Match(page,
            "<input[^>]*name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.False(string.IsNullOrEmpty(token));
        return WebUtility.HtmlDecode(token);
    }

    private async Task<IBrowserContext> OpenQueueAsync(int width)
    {
        var context = await chromium.NewContextAsync(new() { IgnoreHTTPSErrors = true, ViewportSize = new() { Width = width, Height = 844 } });
        var cookie = Assert.Single(host.Alice.Cookies.GetCookies(host.Web).Cast<Cookie>(), item => item.Name == SessionCookie);
        await context.AddCookiesAsync([new Microsoft.Playwright.Cookie
        {
            Name = cookie.Name, Value = cookie.Value, Url = host.Web.AbsoluteUri, HttpOnly = true, Secure = true
        }]);
        await context.NewPageAsync();
        return context;
    }

    private async Task<IBrowserContext> OpenSecondJobFromTheListAsync(int width)
    {
        using var timeout = Timeout();
        var (first, second) = await host.AddJobsAsync(timeout.Token);
        var context = await OpenQueueAsync(width);
        var page = context.Pages.Single();
        await page.GotoAsync(first.AbsoluteUri);
        await ExpectDetailAsync(page, "First fixture job");
        await page.GetByRole(AriaRole.Button, new() { Name = "Back to jobs" }).ClickAsync();
        await page.WaitForURLAsync(Queue);
        await page.Locator(".job-row").Filter(new() { HasText = "Second fixture job" }).ClickAsync();
        await page.WaitForURLAsync(second.AbsoluteUri);
        await ExpectDetailAsync(page, "Second fixture job");
        return context;
    }

    private static Task ExpectDetailAsync(IPage page, string title) =>
        Assertions.Expect(page.Locator(".pane-detail h3")).ToHaveTextAsync(title);

    /// <summary>
    /// Starts the AppHost with Authelia and a dashboard that trusts another issuer once for the class, then signs Alice
    /// and Bob in with the same email. Alice has a private account connection; Bob has none and no jobs.
    /// </summary>
    public sealed class SignInHost : IAsyncLifetime
    {
        private DistributedApplication? _app;
        private readonly SemaphoreSlim _jobs = new(1, 1);

        internal AutheliaFixture Secrets { get; } = new();
        internal Uri Web { get; private set; } = null!;
        internal Uri WrongIssuer { get; private set; } = null!;
        internal Uri Issuer { get; private set; } = null!;
        internal OpenIdConnectConfiguration Discovery { get; private set; } = null!;
        internal DbContextOptions<TayOsDbContext> Options { get; private set; } = null!;
        internal SignedIn Alice { get; private set; } = null!;
        internal SignedIn Bob { get; private set; } = null!;
        internal IHubProtocol Protocol { get; private set; } = null!;
        internal Uri? FirstJob { get; private set; }
        internal Uri? SecondJob { get; private set; }
        private ServiceProvider? _protocolServices;

        public async Task InitializeAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            var cancellation = timeout.Token;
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
                ["Parameters:authelia-password"] = Secrets.Password,
                ["Parameters:authelia-client-secret"] = Secrets.ClientSecret
            });
            // The circuit registry and host log when a pause starts and when the paused circuit's state has been stored.
            builder.CreateResourceBuilder(builder.Resources.OfType<IResourceWithEnvironment>().Single(resource => resource.Name == "os-web"))
                .WithEnvironment("Logging__LogLevel__Microsoft.AspNetCore.Components.Server.Circuits", "Debug");
            _app = await builder.BuildAsync(cancellation);
            await _app.StartAsync(cancellation);
            try
            {
                await _app.ResourceNotifications.WaitForResourceHealthyAsync("os-web", cancellation);
                await _app.ResourceNotifications.WaitForResourceHealthyAsync("os-web-wrong-issuer", cancellation);
                // Authelia's health check reads its HTTPS health endpoint, so discovery is served once it reports healthy.
                await _app.ResourceNotifications.WaitForResourceHealthyAsync("authelia", cancellation);
            }
            catch (DistributedApplicationException error)
            {
                throw new InvalidOperationException(await RecentLogsAsync(), error);
            }

            Web = _app.GetEndpoint("os-web", "https");
            WrongIssuer = _app.GetEndpoint("os-web-wrong-issuer", "https");
            Issuer = new UriBuilder(_app.GetEndpoint("authelia", "https")) { Host = "127.0.0.1" }.Uri;
            using (var anonymous = AutheliaFixture.CreateClient(new CookieContainer()))
                Discovery = await ReadDiscoveryAsync(anonymous, Issuer, cancellation);
            Options = new DbContextOptionsBuilder<TayOsDbContext>()
                .UseTaylorOsPostgres(await _app.GetConnectionStringAsync("taylordb", cancellation)).Options;
            Alice = await SignInAsync("alice", cancellation);
            Bob = await SignInAsync("bob", cancellation);
            await using var db = new TayOsDbContext(Options);
            db.SetOwner(Alice.User.OwnerId);
            db.AccountConnections.Add(new AccountConnection
            {
                OwnerId = Alice.User.OwnerId, Alias = "alice-private", Provider = "test", CreatedAtUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(cancellation);
            Protocol = CreateBlazorProtocol(out var protocolServices);
            _protocolServices = protocolServices;
        }

        public async Task DisposeAsync()
        {
            Alice?.Dispose();
            Bob?.Dispose();
            _protocolServices?.Dispose();
            Secrets.Dispose();
            _jobs.Dispose();
            if (_app is not null)
                await _app.DisposeAsync();
        }

        /// <summary>Signs a user in through Authelia in a new cookie jar and reads the user it signed in.</summary>
        internal async Task<SignedIn> SignInAsync(string username, CancellationToken cancellation)
        {
            var cookies = new CookieContainer();
            var client = AutheliaFixture.CreateClient(cookies);
            using var callback = await AutheliaSignInTests.SignInAsync(client, Web, Secrets, username, cancellation);
            if (callback.StatusCode != HttpStatusCode.Redirect)
                throw new InvalidOperationException($"Signing {username} in returned {callback.StatusCode}.");
            await using var db = new TayOsDbContext(Options);
            var users = await db.AppUsers.IgnoreQueryFilters().AsNoTracking().ToListAsync(cancellation);
            // Alice signs in first, then Bob; later sign-ins are Alice's again.
            var user = Alice is null ? users.Single()
                : username == "alice" ? users.Single(item => item.OwnerId == Alice.User.OwnerId)
                : users.Single(item => item.OwnerId != Alice.User.OwnerId);
            return new(cookies, client, user);
        }

        /// <summary>Adds two completed jobs for Alice once for the class and returns their detail addresses.</summary>
        internal async Task<(Uri First, Uri Second)> AddJobsAsync(CancellationToken cancellation)
        {
            await _jobs.WaitAsync(cancellation);
            try
            {
                if (FirstJob is null || SecondJob is null)
                {
                    var jobOptions = new DbContextOptionsBuilder<TayOsDbContext>(Options).UseModelPlugins([new JobsModel()]).Options;
                    await using var jobs = new TayOsDbContext(jobOptions);
                    jobs.SetOwner(Alice.User.OwnerId);
                    var first = AddJob(jobs, Alice.User.OwnerId, "First fixture job");
                    var second = AddJob(jobs, Alice.User.OwnerId, "Second fixture job");
                    await jobs.SaveChangesAsync(cancellation);
                    (FirstJob, SecondJob) = (new Uri(Web, $"queue/jobs/{first}"), new Uri(Web, $"queue/jobs/{second}"));
                }
                return (FirstJob, SecondJob);
            }
            finally
            {
                _jobs.Release();
            }
        }

        /// <summary>
        /// Starts watching os-web's log for the next circuit pause to start and for that circuit to be disposed. Blazor
        /// persists a declined pause's state before it disposes the circuit, and logs a failure if persisting throws.
        /// Pauses already logged, including earlier tests' pauses, are skipped.
        /// </summary>
        internal async Task<Task> WaitForPausedStateStoredAsync(CancellationToken cancellation)
        {
            Assert.True(_app!.ResourceNotifications.TryGetCurrentState("os-web", out var webState));
            var logs = _app.Services.GetRequiredService<ResourceLoggerService>();
            var earlier = new HashSet<string>(StringComparer.Ordinal);
            await foreach (var batch in logs.GetAllAsync(webState!.ResourceId).WithCancellation(cancellation))
            {
                foreach (var line in batch)
                {
                    if (PauseStarted().Match(line.Content) is { Success: true } started)
                        earlier.Add(started.Groups[1].Value);
                }
            }
            return AutheliaSignInTests.WaitForPausedStateStoredAsync(logs.WatchAsync(webState.ResourceId), earlier, cancellation);
        }

        private async Task<string> RecentLogsAsync()
        {
            var logs = _app!.Services.GetRequiredService<ResourceLoggerService>();
            var lines = new List<string>();
            foreach (var resource in new[] { "authelia", "postgres", "os-web", "os-web-wrong-issuer" })
            {
                await foreach (var batch in logs.GetAllAsync(resource))
                    lines.AddRange(batch.TakeLast(25).Select(line => $"{resource}: {line.Content}"));
            }
            return string.Join('\n', lines);
        }

        private static Guid AddJob(TayOsDbContext jobs, Guid ownerId, string title)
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

    internal sealed record SignedIn(CookieContainer Cookies, HttpClient Client, AppUser User) : IDisposable
    {
        public void Dispose() => Client.Dispose();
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

    private static IHubProtocol CreateBlazorProtocol(out ServiceProvider services)
    {
        var collection = new ServiceCollection();
        collection.AddRazorComponents().AddInteractiveServerComponents();
        services = collection.BuildServiceProvider();
        return Assert.Single(services.GetServices<IHubProtocol>(), p => p.Name == "blazorpack");
    }

    /// <summary>
    /// Waits for os-web to log that a circuit pause started and that the same circuit was then disposed. Blazor persists
    /// a declined pause's state before it disposes the circuit, and logs a failure if persisting throws. Pauses in
    /// <paramref name="earlier"/> were logged before this one.
    /// </summary>
    private static async Task WaitForPausedStateStoredAsync(IAsyncEnumerable<IReadOnlyList<LogLine>> logs,
        IReadOnlySet<string> earlier, CancellationToken cancellation)
    {
        string? circuit = null;
        await foreach (var batch in logs.WithCancellation(cancellation))
        {
            foreach (var line in batch)
            {
                var content = line.Content;
                Assert.DoesNotContain("An exception occurred while persisting circuit", content, StringComparison.Ordinal);
                Assert.DoesNotContain("Failed to pause circuit", content, StringComparison.Ordinal);
                if (circuit is null && PauseStarted().Match(content) is { Success: true } started
                    && !earlier.Contains(started.Groups[1].Value))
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
