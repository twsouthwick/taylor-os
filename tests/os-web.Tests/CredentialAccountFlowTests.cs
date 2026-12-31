using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AngleSharp.Html.Parser;
using Bunit;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Data;
using TayOs.Jobs;
using TayOs.Provider.HomeAssistant;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class CredentialAccountFlowTests(PostgresFixture postgres)
{
    private const string ProviderId = "synthetic-server";
    private const string Connect = "/auth/accounts/credentials/" + ProviderId + "/connect";
    private const string Address = "https://calendar.example.test/private/embedded-secret";
    private const string OldSecret = "old-synthetic-secret";
    private const string NewSecret = "new-synthetic-secret";
    private const string HomeAssistantProviderId = "homeassistant";
    private const string HomeAssistantConnect = "/auth/accounts/credentials/" + HomeAssistantProviderId + "/connect";

    [Theory]
    [InlineData("dns", "credential-unavailable")]
    [InlineData("timeout", "credential-unavailable")]
    [InlineData("blocked", "credential-invalid")]
    [Trait("Category", "Unit")]
    public async Task PrivateResolutionDistinguishesAnUnavailableServerFromABlockedAddress(string failure, string outcome)
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var waitingForDns = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var network = new CredentialPrivateNetwork(new() { Enabled = true }, async (_, ct) =>
        {
            switch (failure)
            {
                case "dns":
                    throw new SocketException((int)SocketError.HostNotFound);
                case "blocked":
                    return [IPAddress.Loopback];
                case "timeout":
                    waitingForDns.SetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, clock, ct);
                    throw new InvalidOperationException("DNS did not time out.");
                default:
                    throw new ArgumentOutOfRangeException(nameof(failure));
            }
        }, (_, _) => throw new InvalidOperationException("An unresolved or blocked address can't be dialed."));
        await using var host = await ConnectedAccountTestHost.StartAsync(new OwnerStores(), clock, configure: tayOs =>
        {
            tayOs.AddHomeAssistant().AddAccountBindingClients();
            tayOs.Builder.Services.AddSingleton(network);
        }, optIn: false);
        using var browser = await host.SignInAsync(Guid.NewGuid());

        // Act
        var connecting = PostHomeAssistantAsync(browser, HomeAssistantConnect, "http://server.lan:8123", OldSecret);
        if (failure == "timeout")
        {
            await waitingForDns.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.Advance(CredentialAccountHttp.Timeout);
        }
        using var response = await connecting;

        // Assert
        Assert.Equal($"/connections/accounts?accounts={outcome}", response.Headers.Location?.OriginalString);
        Assert.Contains("temporarily unavailable", AccountsOutcomes.Message("credential-unavailable"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [Trait("Category", "Unit")]
    public async Task UnavailabilityAndFailedTokenReplacementDoNotChangeTheSavedGrant(HttpStatusCode replacementFailure)
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var savedStatus = HttpStatusCode.OK;
        using var transport = new ResponseTransport(request =>
        {
            var status = request.Headers.Authorization?.Parameter == OldSecret ? savedStatus : replacementFailure;
            return new(status)
            {
                Content = new StringContent(request.RequestUri!.AbsolutePath == "/api/"
                    ? """{"message":"API running."}""" : """{"version":"2026.12.0"}""")
            };
        });
        await using var host = await ConnectedAccountTestHost.StartAsync(new OwnerStores(), clock, configure: tayOs =>
        {
            tayOs.AddHomeAssistant().AddJobStateStore().AddUserFeatures().AddAccountFeatures().AddAccountBindingClients();
            tayOs.Builder.Services.AddSingleton<IDbContextFactory<TayOsDbContext>>(sp =>
                new InMemoryContexts([.. sp.GetServices<IDbModelBuilderPlugin>()]));
            tayOs.Builder.Services.AddSingleton<ProtectedJobData>();
            tayOs.Builder.Services.AddOwnerChanges();
            tayOs.Builder.Services.AddHttpClient(CredentialAccountHttp.ClientName).ConfigurePrimaryHttpMessageHandler(() => transport);
        }, optIn: false);
        var factory = host.Services.GetRequiredService<IDbContextFactory<TayOsDbContext>>();
        var userId = await new AppUserStore(factory, clock).ResolveAsync("https://login.example.test", "alice", null, default);
        await using var user = await host.Services.OpenUserAsync(userId);
        using var browser = await host.SignInAsync(userId);
        using var otherBrowser = await host.SignInAsync(Guid.NewGuid());
        const string address = "https://assistant.example.test";
        using var connected = await PostHomeAssistantAsync(browser, HomeAssistantConnect, address, OldSecret);
        var store = user.AccountStore(HomeAssistantProviderId);
        var originals = await store.LoadAllAsync(default);
        var original = originals.Single();
        var check = $"/auth/accounts/credentials/check/{original.ConnectionId}";

        // Act
        using var replacement = await PostHomeAssistantAsync(browser,
            $"/auth/accounts/credentials/{HomeAssistantProviderId}/reconnect/{original.ConnectionId}", address, NewSecret);
        var replacementPage = replacementFailure == HttpStatusCode.ServiceUnavailable
            ? null : await replacement.Content.ReadAsStringAsync();
        var afterReplacement = await store.GetGrantAsync(original.ConnectionId, default);
        using var missingToken = await browser.PostAsync(check, includeAntiforgery: false);
        using var wrongOwner = await otherBrowser.PostAsync(check);
        savedStatus = HttpStatusCode.ServiceUnavailable;
        using var response = await browser.PostAsync(check);
        var saved = (await store.GetGrantAsync(original.ConnectionId, default))!;

        // Assert
        Assert.Equal("/connections/accounts?accounts=connected", connected.Headers.Location?.OriginalString);
        Assert.Single(originals);
        if (replacementFailure == HttpStatusCode.ServiceUnavailable)
            Assert.Equal("/connections/accounts?accounts=credential-unavailable", replacement.Headers.Location?.OriginalString);
        else
            Assert.Contains("rejected the access token", replacementPage!);
        Assert.False(afterReplacement!.CredentialRejected);
        Assert.Equal(HttpStatusCode.BadRequest, missingToken.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, wrongOwner.StatusCode);
        Assert.Equal($"/connections/accounts/{original.ConnectionId}?accounts=credential-unavailable", response.Headers.Location?.OriginalString);
        Assert.False(saved.CredentialRejected);
        Assert.Equal(original.Revision, saved.Revision);
        Assert.Equal($"Bearer {OldSecret}", saved.Credential?.Authorization);
    }

    private static Task<HttpResponseMessage> PostHomeAssistantAsync(Browser browser, string path, string address, string token) =>
        browser.SendAsync(HttpMethod.Post, path, new FormUrlEncodedContent([
            new("credential.server", address),
            new("credential.token", token),
            new("access", CalendarAccountAccess.ReadId),
            new("__RequestVerificationToken", browser.Session.AntiforgeryToken)
        ]));

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [Trait("Category", "Unit")]
    public async Task OnlyTheOwnerCanConfirmAPrivateConnectionBeforeItExpires(bool differentOwner, bool expired)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var clock = new FakeTimeProvider();
        var server = new PrivateWire("200 OK\r\nContent-Length: 8\r\nConnection: close\r\n\r\nverified");
        var store = Substitute.For<IProviderAccountStore, ICredentialAccountStore>();
        var credentialStore = (ICredentialAccountStore)store;
        ServerAccountCredential? saved = null;
        credentialStore.SaveCredentialAsync(null, Arg.Any<ProviderAccount>(), Arg.Any<ServerAccountCredential>(),
                CalendarAccountAccess.Read, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                saved = call.Arg<ServerAccountCredential>();
                return new ConnectedAccountSave("connected");
            });
        await using var host = await ConnectedAccountTestHost.StartAsync(new OwnerStores(), clock, configure: tayOs =>
        {
            tayOs.AddCredentialAccountProvider<FakeProvider, CredentialRow>(FakeProvider.ServerKind, FakeProvider.Fields)
                .AddCredentialAccountAccess(ProviderId, CalendarAccountAccess.ReadId, typeof(CalendarProbe))
                .UseAccountStores((id, provider) => id == owner && provider == ProviderId ? store : null)
                .AddAccountBindingClients();
            tayOs.Builder.Services.AddSingleton(server.Network);
        }, optIn: false);
        using var browser = await host.SignInAsync(owner);
        const string address = "http://calendar.lan:8090/private/embedded-secret";
        using var prompt = await PostAsync(browser, Connect, address, OldSecret);
        var page = await prompt.Content.ReadAsStringAsync();
        var promptDials = server.Dials.ToArray();
        var promptSaved = saved;
        var fields = new HtmlParser().ParseDocument(page).QuerySelectorAll("form input")
            .ToDictionary(input => input.GetAttribute("name")!, input => input.GetAttribute("value")!);
        using var otherBrowser = differentOwner ? await host.SignInAsync(Guid.NewGuid()) : null;
        if (otherBrowser is not null)
            fields["__RequestVerificationToken"] = otherBrowser.Session.AntiforgeryToken;
        if (expired)
            clock.Advance(TimeSpan.FromMinutes(5));
        server.Answer = IPAddress.Parse("192.168.10.16");

        // Act
        using var confirmed = await (otherBrowser ?? browser).SendAsync(HttpMethod.Post, Connect, new FormUrlEncodedContent(fields));

        // Assert
        Assert.Equal(HttpStatusCode.OK, prompt.StatusCode);
        Assert.Contains("http://calendar.lan:8090", page);
        Assert.Contains("192.168.10.15", page);
        Assert.Contains("without encryption", page);
        Assert.DoesNotContain("embedded-secret", page);
        Assert.DoesNotContain(OldSecret, page);
        Assert.True(prompt.Headers.CacheControl?.NoStore);
        Assert.Empty(promptDials);
        Assert.Null(promptSaved);
        if (differentOwner || expired)
        {
            Assert.Equal("/connections/accounts?accounts=credential-confirmation-expired", confirmed.Headers.Location?.OriginalString);
            Assert.Null(saved);
            Assert.Empty(server.Dials);
            return;
        }
        Assert.Equal("/connections/accounts?accounts=connected", confirmed.Headers.Location?.OriginalString);
        Assert.Equal(address, saved?.Address.AbsoluteUri);
        Assert.Equal("192.168.10.15", saved?.ConfirmedAddress);
        Assert.Equal(1, server.Lookups);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("192.168.10.15"), 8090), Assert.Single(server.Dials));
        var request = string.Concat(server.Requests);
        Assert.Contains("Host: calendar.lan:8090\r\n", request);
        Assert.Contains($"Authorization: Bearer {OldSecret}\r\n", request);
    }

    [Theory]
    [InlineData("https://calendar.lan/", "192.168.20.1", null)]
    [InlineData("http://calendar.lan/", "8.8.8.8", null)]
    [InlineData("https://calendar.lan/", "169.254.169.254", null)]
    [InlineData("https://calendar.lan/", "192.168.10.15", "8.8.8.8")]
    [Trait("Category", "Unit")]
    public async Task PrivatePreflightRejectsUnapprovedDestinationsAndPublicHttp(string address, string firstAnswer, string? secondAnswer)
    {
        // Arrange
        IPAddress[] answers = secondAnswer is null ? [IPAddress.Parse(firstAnswer)] : [IPAddress.Parse(firstAnswer), IPAddress.Parse(secondAnswer)];
        var network = new CredentialPrivateNetwork(new() { Enabled = true, AllowedRanges = ["192.168.10.0/24"] },
            (_, _) => ValueTask.FromResult(answers));
        var http = new CredentialAccountHttp(new StubHandlerFactory(), new FakeTimeProvider(), network);

        // Act
        var exception = await Record.ExceptionAsync(() => http.ResolveAsync(new(new Uri(address)), default).AsTask());

        // Assert
        Assert.IsType<DestinationBlockedException>(exception);
    }

    [Theory]
    [InlineData("https://192.168.10.15/")]
    [InlineData("http://calendar.lan/")]
    [Trait("Category", "Unit")]
    public void PrivateAddressesAndHttpAreNotAcceptedByDefault(string address)
    {
        // Arrange
        var http = new CredentialAccountHttp(new StubHandlerFactory(), new FakeTimeProvider(), new CredentialPrivateNetwork());

        // Act
        var credential = http.Normalize(new(new Uri(address)));

        // Assert
        Assert.Null(credential);
    }

    [Theory]
    [InlineData("100.64.10.15", false, false, false)]
    [InlineData("100.64.10.15", true, false, true)]
    [InlineData("fd12::15", true, false, false)]
    [InlineData("fd12::15", false, true, true)]
    [InlineData("100.100.100.200", true, true, false)]
    [InlineData("fd00:ec2::254", true, true, false)]
    [Trait("Category", "Unit")]
    public void OptionalPrivateFamiliesRequireTheirOwnOptInAndStillExcludeMetadata(string address, bool cgnat, bool ula, bool expected)
    {
        // Arrange
        var network = new CredentialPrivateNetwork(new CredentialPrivateNetworkOptions
            { Enabled = true, AllowCarrierGradeNat = cgnat, AllowIpv6UniqueLocal = ula });

        // Act
        var allowed = network.Allows(IPAddress.Parse(address));

        // Assert
        Assert.Equal(expected, allowed);
    }

    [Theory]
    [InlineData("100.64.0.0/10")]
    [InlineData("fc00::/7")]
    [InlineData("0.0.0.0/0")]
    [InlineData("192.0.0.0/8")]
    [Trait("Category", "Unit")]
    public void AnExplicitRangeCannotEnableAnUnapprovedNetwork(string range)
    {
        // Arrange
        var options = new CredentialPrivateNetworkOptions { Enabled = true, AllowedRanges = [range] };

        // Act
        var valid = CredentialPrivateNetwork.IsValid(options);

        // Assert
        Assert.False(valid);
    }

    [Theory]
    [InlineData("192.168.10.15", "http://192.168.10.15:8080/")]
    [InlineData("fd12::15", "http://[fd12::15]:8080/")]
    [Trait("Category", "Unit")]
    public async Task PrivateClientsRetainTheConfirmedLiteralAndPort(string ip, string address)
    {
        // Arrange
        var server = new PrivateWire("200 OK\r\nContent-Length: 8\r\nConnection: close\r\n\r\nverified");
        var http = new CredentialAccountHttp(new StubHandlerFactory(), new FakeTimeProvider(), server.Network);
        using var client = http.Create(new(new Uri(address)) { ConfirmedAddress = ip });

        // Act
        using var response = await client.GetAsync("/");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new IPEndPoint(IPAddress.Parse(ip), 8080), Assert.Single(server.Dials));
        Assert.Equal(0, server.Lookups);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task APrivateClientDoesNotFollowEvenASameOriginRedirect()
    {
        // Arrange
        var server = new PrivateWire("302 Found\r\nLocation: /other\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        var http = new CredentialAccountHttp(new StubHandlerFactory(), new FakeTimeProvider(), server.Network);
        using var client = http.Create(new(new Uri("http://calendar.lan/")) { ConfirmedAddress = "192.168.10.15" });

        // Act
        var error = await Record.ExceptionAsync(() => client.GetAsync("/"));

        // Assert
        Assert.Equal(AccountProviderFailure.Incomplete, Assert.IsType<AccountProviderException>(error).Failure);
        Assert.Single(server.Dials);
        Assert.Equal(0, server.Lookups);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AKeyExchangedAtAConfirmedPrivateAddressKeepsThatPin()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var server = new PrivateWire("200 OK\r\nContent-Length: 8\r\nConnection: close\r\n\r\nverified");
        var http = new CredentialAccountHttp(new StubHandlerFactory(), clock, server.Network);
        var credential = new ServerAccountCredential(new Uri("http://calendar.lan:8080/")) { ConfirmedAddress = "192.168.10.15" };

        // Act
        var verified = await http.VerifyAsync(new ExchangingProvider(clock), credential,
            new Dictionary<string, string> { ["password"] = OldSecret }, CalendarAccountAccess.Read, default, _ => Task.CompletedTask);

        // Assert
        Assert.NotNull(verified);
        Assert.Equal("192.168.10.15", verified.Value.Credential.ConfirmedAddress);
        Assert.Equal("Bearer verified", verified.Value.Credential.Authorization);
        Assert.All(server.Dials, dial => Assert.Equal(new IPEndPoint(IPAddress.Parse("192.168.10.15"), 8080), dial));
        Assert.Equal(3, server.Dials.Count);
        Assert.Equal(0, server.Lookups);
    }

    [Theory]
    [InlineData("antiforgery", null, 0)]
    [InlineData("invalid-address", "credential-invalid", 0)]
    [InlineData("failed-verification", "credential-verification-failed", 1)]
    [Trait("Category", "Unit")]
    public async Task AnUnverifiedCredentialIsNeverSaved(string guard, string? outcome, int requests)
    {
        // Arrange
        var factory = new InMemoryContexts(new CredentialModel());
        var clock = new FakeTimeProvider();
        var server = new FakeTransport();
        var owner = await ResolveCredentialOwnerAsync(factory, clock, "alice");
        await using var host = await StartCredentialHostAsync(factory, clock, server);
        using var browser = await host.SignInAsync(owner);
        await using var user = await host.Services.OpenUserAsync(owner);
        var store = user.AccountStore(ProviderId);

        // Act
        using var response = await PostAsync(browser, Connect, guard == "invalid-address" ? "https://127.0.0.1/hidden" : Address,
            guard == "failed-verification" ? "rejected" : OldSecret, antiforgery: guard != "antiforgery");
        var grants = await store.LoadAllAsync(default);

        // Assert
        if (outcome is null)
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        else
            AssertOutcome(response, outcome);
        Assert.Empty(grants);
        Assert.Equal(requests, server.Requests.Count);
        AssertCredentialRequests(server);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConnectingPersistsOnlyTheProtectedCredentialAndBindsItsSelectedAccess()
    {
        // Arrange
        var factory = new InMemoryContexts(new CredentialModel());
        var clock = new FakeTimeProvider();
        var owner = await ResolveCredentialOwnerAsync(factory, clock, "alice");
        var server = new FakeTransport();
        await using var host = await StartCredentialHostAsync(factory, clock, server);
        using var browser = await host.SignInAsync(owner);
        await using var user = await host.Services.OpenUserAsync(owner);
        await using var db = await new OwnerContexts(factory).CreateDbContextAsync(owner);

        // Act
        using var connected = await PostAsync(browser, Connect, "webcal" + Address["https".Length..], OldSecret);
        var grants = await user.AccountStore(ProviderId).LoadAllAsync(default);
        var row = await db.Set<CredentialRow>().SingleAsync();
        var protectedCredential = Encoding.UTF8.GetString(row.ProtectedCredential);
        var accounts = await user.ReadAccountsAsync(default);
        var account = accounts.Single();
        var probe = account.Features.Get<CalendarProbe>();
        var read = probe is null ? null : await probe.ReadAsync();

        // Assert
        AssertOutcome(connected, "connected");
        var original = Assert.Single(grants);
        Assert.Equal(CalendarAccountAccess.Read, original.Access);
        Assert.Equal("https://calendar.example.test", original.DisplayName);
        Assert.Equal(OldSecret, original.Credential!.Authorization?.Split(' ')[1]);
        Assert.Throws<InvalidOperationException>(() => original.Tokens);
        Assert.DoesNotContain(OldSecret, protectedCredential);
        Assert.DoesNotContain("embedded-secret", protectedCredential);
        Assert.Single(accounts);
        Assert.IsType<CalendarProbe>(probe);
        Assert.Null(account.Features.Get<TasksProbe>());
        Assert.Equal("verified", read);
        AssertCredentialRequests(server);
    }

    [PostgresFact]
    public async Task CheckingAndReplacingARejectedCredentialFencesTheOldRevision()
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = await CreateCredentialContextsAsync(database);
        var clock = new FakeTimeProvider();
        var owner = await ResolveCredentialOwnerAsync(factory, clock, "alice");
        var server = new FakeTransport();
        await using var host = await StartCredentialHostAsync(factory, clock, server);
        using var browser = await host.SignInAsync(owner);
        await using var user = await host.Services.OpenUserAsync(owner);
        var store = user.AccountStore(ProviderId);
        var original = await ConnectCredentialAsync(browser, store);
        var alias = original.ConnectionId;
        server.RejectOld = true;

        // Act
        using var rejected = await browser.PostAsync($"/auth/accounts/credentials/check/{alias}");
        var rejectedMarker = (await user.ReadAccountAsync(alias, default))!.Features.Get<AccountCredentialUpdateRequired>();
        var rejectedGrant = await store.GetGrantAsync(alias, default);
        using var updated = await PostAsync(browser, CredentialReconnect(alias), Address, NewSecret, displayName: "School calendar");
        var renewed = (await store.GetGrantAsync(alias, default))!;
        await user.CredentialAccountStore(ProviderId).MarkCredentialRejectedAsync(alias, original.Revision, default);
        var afterStaleRejection = await store.GetGrantAsync(alias, default);
        var renewedAccount = (await user.ReadAccountAsync(alias, default))!;
        var renewedRead = await renewedAccount.Features.Get<CalendarProbe>()!.ReadAsync();
        var staleBinding = await user.BindAccountAsync(alias, original.Revision, default);

        // Assert
        Assert.Equal($"/connections/accounts/{alias}?accounts=credential-check-rejected", rejected.Headers.Location?.OriginalString);
        Assert.NotNull(rejectedMarker);
        Assert.True(rejectedGrant!.CredentialRejected);
        AssertOutcome(updated, "credential-updated");
        Assert.Equal("School calendar", renewed.DisplayName);
        Assert.NotEqual(original.Revision, renewed.Revision);
        Assert.False(afterStaleRejection!.CredentialRejected);
        Assert.Null(renewedAccount.Features.Get<AccountCredentialUpdateRequired>());
        Assert.Equal("verified", renewedRead);
        Assert.Equal(AccountGrantBindingStatus.RevisionChanged, staleBinding.Status);
        AssertCredentialRequests(server);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyTheGrantOwnerCanMutateOrRemoveTheConnection(bool attemptReconnect)
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = await CreateCredentialContextsAsync(database);
        var clock = new FakeTimeProvider();
        var owner = await ResolveCredentialOwnerAsync(factory, clock, "alice");
        var other = await ResolveCredentialOwnerAsync(factory, clock, "bob");
        var server = new FakeTransport();
        await using var host = await StartCredentialHostAsync(factory, clock, server);
        using var browser = await host.SignInAsync(owner);
        using var otherBrowser = await host.SignInAsync(other);
        await using var user = await host.Services.OpenUserAsync(owner);
        var store = user.AccountStore(ProviderId);
        var original = await ConnectCredentialAsync(browser, store);
        var alias = original.ConnectionId;
        var remove = $"/auth/accounts/remove/{alias}";

        // Act
        using var denied = attemptReconnect
            ? await PostAsync(otherBrowser, CredentialReconnect(alias), Address, NewSecret)
            : await otherBrowser.PostAsync(remove);
        var afterDenial = await store.GetGrantAsync(alias, default);
        using var removed = await browser.PostAsync(remove);
        var remainingAccounts = await user.ReadAccountsAsync(default);
        var remainingGrants = await store.LoadAllAsync(default);

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.Equal(original.Revision, afterDenial?.Revision);
        Assert.Equal("/connections/accounts?accounts=removed-credential", removed.Headers.Location?.OriginalString);
        Assert.Empty(remainingAccounts);
        Assert.Empty(remainingGrants);
        AssertCredentialRequests(server);
    }

    private static async Task<IDbContextFactory<TayOsDbContext>> CreateCredentialContextsAsync(PostgresTestDatabase database)
    {
        var factory = database.CreateContextFactory([new CredentialModel()]);
        await using var db = await factory.CreateDbContextAsync();
        await CreateCredentialTableAsync(db);
        return factory;
    }

    private static Task<Guid> ResolveCredentialOwnerAsync(IDbContextFactory<TayOsDbContext> factory, TimeProvider clock, string subject) =>
        new AppUserStore(factory, clock).ResolveAsync("https://login.example.test", subject, null, default);

    private static Task<ConnectedAccountTestHost> StartCredentialHostAsync(IDbContextFactory<TayOsDbContext> factory,
        TimeProvider clock, FakeTransport server) =>
        ConnectedAccountTestHost.StartAsync(new OwnerStores(), clock, configure: tayOs =>
        {
            tayOs.AddCredentialAccountProvider<FakeProvider, CredentialRow>(FakeProvider.ServerKind, FakeProvider.Fields)
                .AddCredentialAccountAccess(ProviderId, CalendarAccountAccess.ReadId, typeof(CalendarProbe), typeof(ICredentialConnectionCheck))
                .AddCredentialAccountAccess(ProviderId, TasksAccountAccess.ReadId, typeof(TasksProbe))
                .AddFeatureProvider<IAccountFeatureContext, FakeLink>()
                .AddJobStateStore().AddUserFeatures().AddAccountFeatures().AddAccountBindingClients();
            tayOs.Builder.Services.AddSingleton(factory);
            tayOs.Builder.Services.AddSingleton<ProtectedJobData>();
            tayOs.Builder.Services.AddOwnerChanges();
            tayOs.Builder.Services.AddHttpClient(CredentialAccountHttp.ClientName).ConfigurePrimaryHttpMessageHandler(() => server);
        }, optIn: false);

    private static async Task<AccountGrant> ConnectCredentialAsync(Browser browser, IProviderAccountStore store)
    {
        using var response = await PostAsync(browser, Connect, Address, OldSecret);
        return (await store.LoadAllAsync(default)).Single();
    }

    private static string CredentialReconnect(string alias) => $"/auth/accounts/credentials/{ProviderId}/reconnect/{alias}";

    private static void AssertCredentialRequests(FakeTransport server) =>
        Assert.All(server.Requests, request =>
        {
            Assert.Equal(Address, request.Address);
            Assert.Equal(HttpMethod.Get, request.Method);
        });

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConfirmingAVerifiedCredentialSavesOnlyTheExchangedKey()
    {
        // Arrange
        var factory = new InMemoryContexts(new CredentialModel());
        var clock = new FakeTimeProvider();
        var userId = await new AppUserStore(factory, clock).ResolveAsync("https://login.example.test", "alice", null, default);
        using var transport = new ResponseTransport(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => new(HttpStatusCode.OK) { Content = new StringContent(NewSecret) },
            "/access-token" => new(HttpStatusCode.OK) { Content = new StringContent("short-lived-token") },
            _ => new(request.Headers.Authorization?.Parameter == "short-lived-token" ? HttpStatusCode.OK : HttpStatusCode.Unauthorized)
        });
        await using var host = await ConnectedAccountTestHost.StartAsync(new OwnerStores(), clock, configure: tayOs =>
        {
            tayOs.AddCredentialAccountProvider<ExchangingProvider, CredentialRow>(FakeProvider.ServerKind, FakeProvider.Fields)
                .AddCredentialAccountAccess(ProviderId, CalendarAccountAccess.ReadId, typeof(CalendarProbe))
                .AddFeatureProvider<IAccountFeatureContext, FakeLink>()
                .AddJobStateStore().AddUserFeatures().AddAccountFeatures().AddAccountBindingClients();
            tayOs.Builder.Services.AddSingleton<IDbContextFactory<TayOsDbContext>>(factory);
            tayOs.Builder.Services.AddSingleton<ProtectedJobData>();
            tayOs.Builder.Services.AddOwnerChanges();
            tayOs.Builder.Services.AddHttpClient(CredentialAccountHttp.ClientName).ConfigurePrimaryHttpMessageHandler(() => transport);
        }, optIn: false);
        using var browser = await host.SignInAsync(userId);
        await using var user = await host.Services.OpenUserAsync(userId);
        var store = user.AccountStore(ProviderId);
        using var warning = await PostAsync(browser, Connect, Address, OldSecret);
        var html = await warning.Content.ReadAsStringAsync();
        var page = new HtmlParser().ParseDocument(html);
        var fields = page.QuerySelectorAll("input").Select(input =>
            KeyValuePair.Create(input.GetAttribute("name")!, input.GetAttribute("value")!)).ToArray();
        var beforeConfirmation = await store.LoadAllAsync(default);

        // Act
        using var confirmed = await browser.SendAsync(HttpMethod.Post, Connect, new FormUrlEncodedContent(fields));

        // Assert
        Assert.Equal(HttpStatusCode.OK, warning.StatusCode);
        Assert.Contains("Check the requested permissions.", html);
        Assert.DoesNotContain(OldSecret, html);
        Assert.DoesNotContain(NewSecret, html);
        Assert.DoesNotContain(Address, html);
        Assert.Empty(beforeConfirmation);
        Assert.Equal("/connections/accounts?accounts=connected", confirmed.Headers.Location?.OriginalString);
        var grant = Assert.Single(await store.LoadAllAsync(default));
        Assert.Equal($"Bearer {NewSecret}", grant.Credential?.Authorization);
        var account = Assert.Single(await user.ReadAccountsAsync(default));
        Assert.Equal(2, account.Features.Get<AccountKeyCredential>()?.DaysRemaining);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FormDisplaysProviderFieldsWithoutSavedValues()
    {
        // Arrange
        using var bunit = new BunitContext();
        var provider = new AccountProvider("Synthetic server", Connect, [new(TestAccountProviders.CalendarRead, [])], [])
        {
            CredentialFields = FakeProvider.Fields
        };

        // Act
        var form = bunit.Render<AccountAccessChooser>(parameters => parameters
            .Add(component => component.Provider, provider).Add(component => component.Action, Connect)
            .Add(component => component.Initial, CalendarAccountAccess.Read));

        // Assert
        var address = form.Find("input[name='credential.address']");
        var password = form.Find("input[name='credential.password']");
        Assert.Equal("url", address.GetAttribute("type"));
        Assert.Equal("password", password.GetAttribute("type"));
        Assert.Null(address.GetAttribute("value"));
        Assert.Null(password.GetAttribute("value"));
        Assert.Equal("Use an app-specific password.", form.Find($"#{password.GetAttribute("aria-describedby")}").TextContent);
        Assert.Null(address.GetAttribute("aria-describedby"));
        Assert.Null(form.Find("input[name='displayName']").GetAttribute("value"));
        Assert.Equal("Verify and update", form.Find("button[type='submit']").TextContent);
    }

    [Theory]
    [InlineData("https://169.254.169.254/")]
    [InlineData("https://public.example.test/")]
    [Trait("Category", "Unit")]
    public async Task CredentialClientRechecksRedirectsAndNeverSendsAuthCrossOrigin(string redirect)
    {
        // Arrange
        var requests = new List<(string Address, string? Authorization, string? Host)>();
        using var transport = new ResponseTransport(request =>
        {
            requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.Parameter, request.Headers.Host));
            return new HttpResponseMessage(HttpStatusCode.Redirect)
            {
                Headers = { Location = new Uri(requests.Count == 1 ? "/same-origin" : redirect, UriKind.RelativeOrAbsolute) }
            };
        });
        var factory = new StubHandlerFactory(transport);
        var http = new CredentialAccountHttp(factory, new FakeTimeProvider(), new CredentialPrivateNetwork());
        using var client = http.Create(new(new Uri(Address), $"Bearer {OldSecret}"));
        using var request = new HttpRequestMessage(HttpMethod.Get, Address);
        request.Headers.Host = "other.example.test";

        // Act
        var error = await Record.ExceptionAsync(() => client.SendAsync(request));

        // Assert
        Assert.Equal(AccountProviderFailure.Incomplete, Assert.IsType<AccountProviderException>(error).Failure);
        Assert.Equal([Address, "https://calendar.example.test/same-origin"], requests.Select(sent => sent.Address));
        Assert.All(requests, sent =>
        {
            Assert.Equal(OldSecret, sent.Authorization);
            Assert.Null(sent.Host);
        });
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CredentialClientFollowsSameOriginPropfindRedirectsWithTheirBody()
    {
        // Arrange
        var requests = new List<(string Method, string Path, string Body, string? Authorization)>();
        using var transport = new ResponseTransport(request =>
        {
            requests.Add((request.Method.Method, request.RequestUri!.AbsolutePath, request.Content!.ReadAsStringAsync().Result,
                request.Headers.Authorization?.Parameter));
            return request.RequestUri.AbsolutePath == "/.well-known/caldav"
                ? new HttpResponseMessage(HttpStatusCode.MovedPermanently) { Headers = { Location = new Uri("/dav/", UriKind.Relative) } }
                : new HttpResponseMessage(HttpStatusCode.MultiStatus);
        });
        var http = new CredentialAccountHttp(new StubHandlerFactory(transport), new FakeTimeProvider(), new CredentialPrivateNetwork());
        using var client = http.Create(new(new Uri(Address), $"Bearer {OldSecret}"));
        using var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), "/.well-known/caldav") { Content = new StringContent("<propfind/>") };

        // Act
        using var response = await client.SendAsync(request);

        // Assert
        Assert.Equal(HttpStatusCode.MultiStatus, response.StatusCode);
        Assert.Equal([("PROPFIND", "/.well-known/caldav", "<propfind/>"), ("PROPFIND", "/dav/", "<propfind/>")],
            requests.Select(sent => (sent.Method, sent.Path, sent.Body)));
        Assert.All(requests, sent => Assert.Equal(OldSecret, sent.Authorization));
        Assert.Equal("https://calendar.example.test/dav/", response.RequestMessage?.RequestUri?.AbsoluteUri);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ForbiddenResourceDoesNotRejectCredentialsForOtherReads()
    {
        // Arrange
        using var transport = new ResponseTransport(request => new HttpResponseMessage(
            request.RequestUri!.AbsolutePath == "/forbidden" ? HttpStatusCode.Forbidden : HttpStatusCode.OK));
        var http = new CredentialAccountHttp(new StubHandlerFactory(transport), new FakeTimeProvider(), new CredentialPrivateNetwork());
        var rejections = 0;
        using var client = http.Create(new(new Uri(Address), $"Bearer {OldSecret}"), _ =>
        {
            rejections++;
            return Task.CompletedTask;
        });
        // Act
        using var denied = await client.GetAsync("/forbidden");
        using var allowed = await client.GetAsync(Address);

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal(0, rejections);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CredentialClientChecksBodySizeEvenWhenTheCallerOnlyWaitsForHeaders()
    {
        // Arrange
        using var transport = new ResponseTransport(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("") { Headers = { ContentLength = CredentialAccountHttp.MaxResponseBytes + 1L } }
        });
        var http = new CredentialAccountHttp(new StubHandlerFactory(transport), new FakeTimeProvider(), new CredentialPrivateNetwork());
        using var client = http.Create(new(new Uri(Address)));

        // Act
        var error = await Record.ExceptionAsync(
            () => client.GetAsync(Address, HttpCompletionOption.ResponseHeadersRead));

        // Assert
        Assert.Equal(AccountProviderFailure.Transient, Assert.IsType<AccountProviderException>(error).Failure);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task VerificationUsesTheExchangedTokenRatherThanTheSubmittedPassword()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var provider = new ExchangingProvider(clock);
        using var transport = new ResponseTransport(request => request.RequestUri!.AbsolutePath switch
        {
            "/token" => request.Method == HttpMethod.Post && request.Content!.ReadAsStringAsync().GetAwaiter().GetResult() == OldSecret
                ? new(HttpStatusCode.OK) { Content = new StringContent(NewSecret) }
                : new(HttpStatusCode.Unauthorized),
            "/access-token" when request.Headers.Authorization?.Parameter == NewSecret =>
                new(HttpStatusCode.OK) { Content = new StringContent("short-lived-token") },
            _ => new(request.Headers.Authorization?.Parameter == "short-lived-token" ? HttpStatusCode.OK : HttpStatusCode.Unauthorized)
        });
        var http = new CredentialAccountHttp(new StubHandlerFactory(transport), clock, new CredentialPrivateNetwork());

        // Act
        var verified = await http.VerifyAsync(provider, new(new Uri(Address)), new Dictionary<string, string> { ["password"] = OldSecret },
            CalendarAccountAccess.Read, default, _ => Task.CompletedTask);

        // Assert
        Assert.NotNull(verified);
        Assert.Equal($"Bearer {NewSecret}", verified.Value.Credential.Authorization);
        Assert.Equal(clock.GetUtcNow().AddDays(2), verified.Value.Credential.ExpiresAtUtc);
        Assert.Equal("stable-user-id", Assert.IsType<CredentialVerification.Confirm>(verified.Value.Verification).Profile.Id);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AnOverprivilegedKeyIsRefusedWithTheProvidersSafeReason()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var provider = new ExchangingProvider(clock);
        using var transport = new ResponseTransport(request => request.RequestUri!.AbsolutePath is "/token" or "/access-token"
            ? new(HttpStatusCode.OK) { Content = new StringContent(NewSecret) } : new(HttpStatusCode.Forbidden));
        var http = new CredentialAccountHttp(new StubHandlerFactory(transport), clock, new CredentialPrivateNetwork());

        // Act
        var verified = await http.VerifyAsync(provider, new(new Uri(Address)), new Dictionary<string, string> { ["password"] = OldSecret },
            CalendarAccountAccess.Read, default, _ => Task.CompletedTask);

        // Assert
        Assert.NotNull(verified);
        Assert.Equal("Create a read-only key.", Assert.IsType<CredentialVerification.Refused>(verified.Value.Verification).Reason);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AProviderRefusalOfTheSubmittedKeyIsShownBeforeAnythingIsSent()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var server = new PrivateWire("200 OK\r\nContent-Length: 8\r\nConnection: close\r\n\r\nverified");
        var store = Substitute.For<IProviderAccountStore, ICredentialAccountStore>();
        await using var host = await ConnectedAccountTestHost.StartAsync(new OwnerStores(), new FakeTimeProvider(), configure: tayOs =>
        {
            tayOs.AddCredentialAccountProvider<RefusingProvider, CredentialRow>(FakeProvider.ServerKind, FakeProvider.Fields)
                .AddCredentialAccountAccess(ProviderId, CalendarAccountAccess.ReadId, typeof(CalendarProbe))
                .UseAccountStores((id, provider) => id == owner && provider == ProviderId ? store : null)
                .AddAccountBindingClients();
            tayOs.Builder.Services.AddSingleton(server.Network);
        }, optIn: false);
        using var browser = await host.SignInAsync(owner);

        // Act
        using var response = await PostAsync(browser, Connect, "http://calendar.lan:8090/private/embedded-secret", OldSecret);

        // Assert
        var page = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Key refused", page);
        Assert.Contains(RefusingProvider.Reason, page);
        Assert.DoesNotContain(OldSecret, page);
        Assert.Equal(0, server.Lookups);
        Assert.Empty(server.Dials);
        await ((ICredentialAccountStore)store).DidNotReceiveWithAnyArgs()
            .SaveCredentialAsync(default, default!, default!, default, default);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AProviderDeclaredHeaderCarriesTheKeyInsteadOfAuthorization()
    {
        // Arrange
        var requests = new List<(string[]? Keys, bool HasAuthorization)>();
        using var transport = new ResponseTransport(request =>
        {
            requests.Add((request.Headers.TryGetValues("x-api-key", out var values) ? values.ToArray() : null,
                request.Headers.Authorization is not null));
            return new(HttpStatusCode.OK) { Content = new StringContent("verified") };
        });
        var http = new CredentialAccountHttp(new StubHandlerFactory(transport), new FakeTimeProvider(), new CredentialPrivateNetwork());
        var provider = new HeaderProvider("x-api-key");
        var credential = http.Normalize(provider.Validate(Fields(OldSecret))!, provider.CredentialHeader)!;

        // Act
        var verified = await http.VerifyAsync(provider, credential, Fields(OldSecret), CalendarAccountAccess.Read, default,
            _ => Task.CompletedTask);
        using var runtime = http.Create(credential, header: provider.CredentialHeader);
        using var request = new HttpRequestMessage(HttpMethod.Get, Address) { Headers = { { "x-api-key", "caller-supplied" } } };
        using var response = await runtime.SendAsync(request);

        // Assert
        Assert.IsType<ServerAccountCredential>(credential);
        Assert.IsType<CredentialVerification.Accepted>(verified?.Verification);
        Assert.Equal([(OldSecret, false), (OldSecret, false)],
            requests.Select(sent => (sent.Keys is null ? null : Assert.Single(sent.Keys), sent.HasAuthorization)));
    }

    [Theory]
    [InlineData("Authorization")]
    [InlineData("cookie")]
    [InlineData("Host")]
    [InlineData("Proxy-Authorization")]
    [InlineData("X-Forwarded-For")]
    [InlineData("Transfer-Encoding")]
    [InlineData("x api key")]
    [Trait("Category", "Unit")]
    public async Task AReservedOrInvalidCredentialHeaderNameIsRefusedBeforeAnyRequest(string header)
    {
        // Arrange
        var requests = 0;
        using var transport = new ResponseTransport(_ =>
        {
            requests++;
            return new(HttpStatusCode.OK) { Content = new StringContent("verified") };
        });
        var http = new CredentialAccountHttp(new StubHandlerFactory(transport), new FakeTimeProvider(), new CredentialPrivateNetwork());
        var provider = new HeaderProvider(header);
        var credential = provider.Validate(Fields(OldSecret))!;

        // Act
        var normalized = http.Normalize(credential, header);
        var verified = await http.VerifyAsync(provider, credential, Fields(OldSecret), CalendarAccountAccess.Read, default,
            _ => Task.CompletedTask);
        using var runtime = http.Create(credential, header: header);
        var error = await Record.ExceptionAsync(() => runtime.GetAsync(Address));

        // Assert
        Assert.Null(normalized);
        Assert.Null(verified);
        Assert.Equal(AccountProviderFailure.Incomplete, Assert.IsType<AccountProviderException>(error).Failure);
        Assert.Equal(0, requests);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ACustomHeaderKeyNeverReachesTheLogs()
    {
        // Arrange
        var logs = new ConcurrentQueue<string>();
        var sent = new ConcurrentQueue<string?>();
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider()).AddOptions()
            .AddSingleton<IDataProtectionProvider, EphemeralDataProtectionProvider>()
            .AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(new ListLoggerProvider(logs)));
        builder.TayOs.AddAccountBindingClients();
        builder.Services.AddHttpClient(CredentialAccountHttp.ClientName).ConfigurePrimaryHttpMessageHandler(() => new ResponseTransport(request =>
        {
            sent.Enqueue(request.Headers.TryGetValues("x-api-key", out var values) ? values.Single() : null);
            return new(HttpStatusCode.Unauthorized);
        }));
        using var app = builder.Build();
        var http = app.Services.GetRequiredService<CredentialAccountHttp>();
        using var client = http.Create(new(new Uri(Address), OldSecret), header: "x-api-key");

        // Act
        var error = await Record.ExceptionAsync(() => client.GetAsync(Address));

        // Assert
        Assert.Equal(AccountProviderFailure.ReconnectRequired, Assert.IsType<AccountProviderException>(error).Failure);
        Assert.Equal([OldSecret], sent);
        Assert.DoesNotContain(logs, line => line.Contains(OldSecret, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AServerThatDoesNotRespondBeforeTheVerificationDeadlineIsReportedAsUnavailable()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        using var transport = new ResponseTransport(_ => new(HttpStatusCode.OK));
        var http = new CredentialAccountHttp(new StubHandlerFactory(transport), clock, new CredentialPrivateNetwork());
        var provider = new SlowProvider();
        var verifying = http.VerifyAsync(provider, new(new Uri(Address), OldSecret), Fields(OldSecret), CalendarAccountAccess.Read,
            default, _ => Task.CompletedTask);
        await Task.WhenAny(provider.Started.Task, verifying);
        var started = provider.Started.Task.IsCompleted;

        // Act
        clock.Advance(CredentialAccountHttp.Timeout);
        var verified = await verifying;

        // Assert
        Assert.True(started);
        Assert.Equal("Synthetic server didn't respond in time. Try again when the server is reachable.",
            Assert.IsType<CredentialVerification.Refused>(verified?.Verification).Reason);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CancellingVerificationIsNotReportedAsAnUnavailableServer()
    {
        // Arrange
        using var transport = new ResponseTransport(_ => new(HttpStatusCode.OK));
        var http = new CredentialAccountHttp(new StubHandlerFactory(transport), new FakeTimeProvider(), new CredentialPrivateNetwork());
        var provider = new SlowProvider();
        using var cancellation = new CancellationTokenSource();
        var verifying = http.VerifyAsync(provider, new(new Uri(Address), OldSecret), Fields(OldSecret), CalendarAccountAccess.Read,
            cancellation.Token, _ => Task.CompletedTask);
        await Task.WhenAny(provider.Started.Task, verifying);
        var started = provider.Started.Task.IsCompleted;

        // Act
        await cancellation.CancelAsync();
        var cancelled = await Record.ExceptionAsync(() => verifying);

        // Assert
        Assert.True(started);
        Assert.IsAssignableFrom<OperationCanceledException>(cancelled);
    }

    private static Dictionary<string, string> Fields(string key) => new() { ["key"] = key };

    private sealed class SlowProvider : ICredentialAccountProvider
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AccountProviderKind Kind => FakeProvider.ServerKind;

        public ServerAccountCredential? Validate(IReadOnlyDictionary<string, string> fields) => new(new Uri(Address), fields["key"]);

        public async Task<ProviderAccount?> VerifyAsync(HttpClient client, ConnectedAccountAccess access, CancellationToken ct)
        {
            Started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return null;
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AConfirmationCanOnlyBeUsedOnceByTheInitiatingOwnerSession()
    {
        // Arrange
        using var pending = new CredentialConfirmations(new EphemeralDataProtectionProvider(), new FakeTimeProvider());
        var binding = new CredentialConfirmations.Binding(Guid.NewGuid(), "original-session", ProviderId, Guid.NewGuid());
        var verified = new CredentialConfirmations.Verified(new("stable-user-id", "Calendar"), new(new Uri(Address), NewSecret),
            CalendarAccountAccess.Read, new(binding.Connection!.Value.ToString("N"), Guid.NewGuid()), []);
        var ticket = pending.Issue(binding, verified)!;

        // Act
        var wrongOwner = pending.Take(binding with { Owner = Guid.NewGuid() }, ticket);
        var wrongSession = pending.Take(binding with { Session = "other-session" }, ticket);
        var confirmed = pending.Take(binding, ticket);
        var replayed = pending.Take(binding, ticket);

        // Assert
        Assert.IsType<string>(ticket);
        Assert.Null(wrongOwner);
        Assert.Null(wrongSession);
        Assert.NotNull(confirmed);
        Assert.Equal(verified.Target, confirmed.Target);
        Assert.Equal(verified.Access, confirmed.Access);
        Assert.Equal(verified.Credential, confirmed.Credential);
        Assert.Null(replayed);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AConfirmationCannotBeUsedAtItsExpiry()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        using var pending = new CredentialConfirmations(new EphemeralDataProtectionProvider(), clock);
        var binding = new CredentialConfirmations.Binding(Guid.NewGuid(), "original-session", ProviderId, null);
        var ticket = pending.Issue(binding, new(new("stable-user-id", "Calendar"),
            new(new Uri(Address)), CalendarAccountAccess.Read, null, []))!;
        clock.Advance(TimeSpan.FromMinutes(5));

        // Act
        var expired = pending.Take(binding, ticket);

        // Assert
        Assert.IsType<string>(ticket);
        Assert.Null(expired);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AccessTokenIsReusedUntilExpiryAndRenewedWithTheSavedKey()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var exchanges = 0;
        List<string?> authorizations = [];
        using var transport = new ResponseTransport(request =>
        {
            authorizations.Add(request.Headers.Authorization?.Parameter);
            return new(HttpStatusCode.OK) { Content = new StringContent($"token-{++exchanges}") };
        });
        var http = new CredentialAccountHttp(new StubHandlerFactory(transport), clock, new CredentialPrivateNetwork());
        using var tokens = new CredentialAccessTokens(http, new EphemeralDataProtectionProvider(), clock);
        var source = new ExchangingProvider(clock);
        var key = new CredentialAccessTokens.Key(Guid.NewGuid(), ProviderId, "alias", Guid.NewGuid());
        var credential = new ServerAccountCredential(new Uri(Address), $"Bearer {OldSecret}");
        Task<CredentialRequestAuthorization> ReadAsync() => tokens.GetAsync(key, source, credential, _ => Task.CompletedTask, default);

        // Act
        var first = await ReadAsync();
        clock.Advance(TimeSpan.FromHours(23));
        var reused = await ReadAsync();
        clock.Advance(TimeSpan.FromHours(1));
        var renewed = await ReadAsync();
        tokens.Remove(key, first.Generation);
        var afterLateRejection = await ReadAsync();

        // Assert
        Assert.Equal("Bearer token-1", first.Value);
        Assert.Equal(first, reused);
        Assert.Equal("Bearer token-2", renewed.Value);
        Assert.Equal(renewed, afterLateRejection);
        Assert.Equal([OldSecret, OldSecret], authorizations);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RejectedShortLivedAuthorizationDoesNotMarkTheSavedKeyRejectedOrReplayTheRequest()
    {
        // Arrange
        var requests = 0;
        var rejections = 0;
        List<Guid> invalidations = [];
        var generation = Guid.NewGuid();
        using var transport = new ResponseTransport(_ =>
        {
            requests++;
            return new(HttpStatusCode.Unauthorized);
        });
        var http = new CredentialAccountHttp(new StubHandlerFactory(transport), new FakeTimeProvider(), new CredentialPrivateNetwork());
        using var client = http.Create(new(new Uri(Address), $"Bearer {OldSecret}"), _ =>
        {
            rejections++;
            return Task.CompletedTask;
        }, accessToken: _ => Task.FromResult(new CredentialRequestAuthorization($"Bearer {NewSecret}", generation)),
            invalidateAccessToken: invalidations.Add);

        // Act
        var failure = await Record.ExceptionAsync(() => client.GetAsync(Address));

        // Assert
        Assert.Equal(AccountProviderFailure.Transient, Assert.IsType<AccountProviderException>(failure).Failure);
        Assert.Equal(1, requests);
        Assert.Equal([generation], invalidations);
        Assert.Equal(0, rejections);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AClientAlreadyBoundToAnExpiredCredentialDoesNotSendAnotherRequest()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var expiry = clock.GetUtcNow().AddDays(2);
        var requests = 0;
        using var transport = new ResponseTransport(_ =>
        {
            requests++;
            return new(HttpStatusCode.OK);
        });
        var http = new CredentialAccountHttp(new StubHandlerFactory(transport), clock, new CredentialPrivateNetwork());
        using var client = http.Create(new(new Uri(Address)) { ExpiresAtUtc = expiry });
        clock.Advance(TimeSpan.FromDays(2));

        // Act
        var expired = await Record.ExceptionAsync(() => client.GetAsync(Address));

        // Assert
        Assert.Equal(AccountProviderFailure.ReconnectRequired, Assert.IsType<AccountProviderException>(expired).Failure);
        Assert.Equal(0, requests);
    }

    private static void AssertOutcome(HttpResponseMessage response, string outcome)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal($"/connections/accounts?accounts={outcome}", response.Headers.Location?.OriginalString);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    private static Task<HttpResponseMessage> PostAsync(Browser browser, string path, string address, string secret,
        bool antiforgery = true, string? displayName = null) =>
        browser.SendAsync(HttpMethod.Post, path, new FormUrlEncodedContent([
            new("access", "calendar.read"), new("credential.address", address), new("credential.password", secret),
            .. displayName is not null ? new[] { KeyValuePair.Create("displayName", displayName) } : [],
            .. antiforgery ? new[] { KeyValuePair.Create("__RequestVerificationToken", browser.Session.AntiforgeryToken) } : []
        ]));

    private static Task CreateCredentialTableAsync(DbContext db) => db.Database.ExecuteSqlRawAsync("""
        CREATE SCHEMA synthetic_credentials;
        CREATE TABLE synthetic_credentials.accounts (
            "OwnerId" uuid NOT NULL,
            "Alias" varchar(64) NOT NULL,
            "ProviderAccountId" varchar(255) COLLATE "C" NOT NULL,
            "Revision" uuid NOT NULL,
            "ProtectedCredential" bytea NOT NULL,
            "CredentialRejected" boolean NOT NULL,
            "Access" text[] NOT NULL,
            PRIMARY KEY ("OwnerId", "Alias"),
            UNIQUE ("OwnerId", "ProviderAccountId"),
            FOREIGN KEY ("OwnerId", "Alias") REFERENCES public.account_connections ("OwnerId", "Alias") ON DELETE CASCADE
        );
        """);

    private sealed class InMemoryContexts(params IDbModelBuilderPlugin[] plugins) : IDbContextFactory<TayOsDbContext>
    {
        private readonly DbContextOptions<TayOsDbContext> _options = new DbContextOptionsBuilder<TayOsDbContext>()
            .UseInMemoryDatabase($"credential-accounts-{Guid.NewGuid():N}")
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .UseModelPlugins(plugins)
            .Options;

        public TayOsDbContext CreateDbContext() => new(_options, new NoLockOperations());
    }

    private sealed class NoLockOperations : IPlatformDatabaseOperations
    {
        public IJobDatabaseOperations Jobs => throw new NotSupportedException();
        public IOwnedRowLockStore RowLocks => throw new NotSupportedException();
        public ICopilotSessionDatabaseOperations CopilotSessions => throw new NotSupportedException();
        public Task LockOwnerAsync(TayOsDbContext db, CancellationToken ct) => Task.CompletedTask;
        public Task LockTokenRefreshAsync(TayOsDbContext db, string connectionId, CancellationToken ct) => throw new NotSupportedException();
        public bool IsUniqueViolation(DbUpdateException exception, string constraintName) => false;
        public int StoreDataProtectionKey(TayOsDbContext db, string friendlyName, string xml) => throw new NotSupportedException();
        public Task<int> StoreImageHandleKeyAsync(TayOsDbContext db, ImageHandleKeyRecord key, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class CredentialRow : CredentialAccountRow;

    private sealed class CredentialModel : IDbModelBuilderPlugin
    {
        public string Name => Schema;
        public string Schema => "synthetic_credentials";
        public void Configure(ModelBuilder modelBuilder) => ProviderAccountRow.Configure(modelBuilder.Entity<CredentialRow>());
    }

    private sealed class FakeProvider : ICredentialAccountProvider
    {
        public static readonly AccountProviderKind ServerKind = new(ProviderId, "Synthetic server");
        public static readonly AccountCredentialField[] Fields =
            [
                new("address", "Server address", AccountCredentialFieldKind.Address),
                new("password", "Password", AccountCredentialFieldKind.Secret) { Help = "Use an app-specific password." }
            ];
        public AccountProviderKind Kind => ServerKind;

        public ServerAccountCredential? Validate(IReadOnlyDictionary<string, string> fields) =>
            Uri.TryCreate(fields["address"], UriKind.Absolute, out var address) ? new(address, $"Bearer {fields["password"]}") : null;

        public async Task<ProviderAccount?> VerifyAsync(HttpClient client, ConnectedAccountAccess access, CancellationToken ct) =>
            await client.GetStringAsync(client.BaseAddress!, ct) == "verified"
                ? new("stable-user-id", client.BaseAddress!.GetLeftPart(UriPartial.Authority)) : null;
    }

    private sealed class RefusingProvider : ICredentialAccountProvider
    {
        public const string Reason = "This kind of key is refused for calendars.";
        public AccountProviderKind Kind => FakeProvider.ServerKind;

        public string? RefuseInput(IReadOnlyDictionary<string, string> fields) => Reason;

        public ServerAccountCredential? Validate(IReadOnlyDictionary<string, string> fields) =>
            throw new InvalidOperationException("A refused key isn't validated.");

        public Task<ProviderAccount?> VerifyAsync(HttpClient client, ConnectedAccountAccess access, CancellationToken ct) =>
            throw new InvalidOperationException("A refused key isn't verified.");
    }

    private sealed class HeaderProvider(string header) : ICredentialAccountProvider
    {
        public AccountProviderKind Kind => FakeProvider.ServerKind;
        public string? CredentialHeader => header;

        public ServerAccountCredential? Validate(IReadOnlyDictionary<string, string> fields) => new(new Uri(Address), fields["key"]);

        public async Task<ProviderAccount?> VerifyAsync(HttpClient client, ConnectedAccountAccess access, CancellationToken ct) =>
            await client.GetStringAsync(client.BaseAddress!, ct) == "verified" ? new("stable-user-id", "Keyed server") : null;
    }

    private sealed class ListLoggerProvider(ConcurrentQueue<string> logs) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new ListLogger(logs);
        public void Dispose() { }

        private sealed class ListLogger(ConcurrentQueue<string> logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                logs.Enqueue($"{formatter(state, exception)} {state} {exception}");
        }
    }

    private sealed class ExchangingProvider(TimeProvider time) : ICredentialAccountExchange, ICredentialAccountTokenSource
    {
        public AccountProviderKind Kind => FakeProvider.ServerKind;

        public ServerAccountCredential? Validate(IReadOnlyDictionary<string, string> fields) => new(new Uri(Address));

        public async Task<ServerAccountCredential?> ExchangeAsync(HttpClient client, IReadOnlyDictionary<string, string> fields,
            CancellationToken ct)
        {
            using var body = new StringContent(fields["password"]);
            using var response = await client.PostAsync("/token", body, ct);
            response.EnsureSuccessStatusCode();
            return new(client.BaseAddress!, $"Bearer {await response.Content.ReadAsStringAsync(ct)}");
        }

        public Task<ProviderAccount?> VerifyAsync(HttpClient client, ConnectedAccountAccess access, CancellationToken ct) =>
            throw new NotSupportedException();

        public async Task<CredentialVerification?> CheckAsync(HttpClient client, ConnectedAccountAccess access, CancellationToken ct)
        {
            using var response = await client.GetAsync(client.BaseAddress!, ct);
            return response.IsSuccessStatusCode
                ? new CredentialVerification.Confirm(new("stable-user-id", "Calendar"), "Check the requested permissions.",
                    time.GetUtcNow().AddDays(2))
                : new CredentialVerification.Refused("Create a read-only key.");
        }

        public async Task<CredentialAccessToken> GetAccessTokenAsync(HttpClient client, CancellationToken ct) =>
            new($"Bearer {await client.GetStringAsync("/access-token", ct)}", time.GetUtcNow().AddDays(1));
    }

    private sealed class FakeLink : IFeatureProvider<IAccountFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            if (context.ProviderRow<CredentialRow>() is not null)
            {
                if (context.Allows(typeof(CalendarProbe)))
                    context.Host.Features.Set(new CalendarProbe(context.Http));
                context.Bind<ICredentialConnectionCheck>(() => new CalendarProbe(context.Http));
                // Deliberately bypass Bind so the outer grant filter has to remove this feature.
                context.Host.Features.Set(new TasksProbe());
            }
            return next();
        }
    }

    private sealed class CalendarProbe(HttpClient http) : ICredentialConnectionCheck
    {
        public Task<string> ReadAsync() => http.GetStringAsync(http.BaseAddress!);

        public async Task<bool> CheckAsync(CancellationToken ct) =>
            await http.GetStringAsync(http.BaseAddress!, ct) == "verified";
    }

    private sealed class TasksProbe;

    private sealed class StubHandlerFactory(HttpMessageHandler? handler = null) : IHttpMessageHandlerFactory
    {
        public HttpMessageHandler CreateHandler(string name) => handler ?? throw new InvalidOperationException("Unexpected public transport.");
    }

    private sealed class ResponseTransport(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(response(request));
    }

    private sealed class PrivateWire(string response)
    {
        private readonly byte[] _response = Encoding.ASCII.GetBytes("HTTP/1.1 " + response);
        public readonly ConcurrentQueue<IPEndPoint> Dials = new();
        public readonly ConcurrentQueue<string> Requests = new();
        public IPAddress Answer { get; set; } = IPAddress.Parse("192.168.10.15");
        public int Lookups { get; private set; }

        public CredentialPrivateNetwork Network => new(new() { Enabled = true, AllowIpv6UniqueLocal = true }, (_, _) =>
        {
            Lookups++;
            return ValueTask.FromResult(new[] { Answer });
        }, (endpoint, _) =>
        {
            Dials.Enqueue(endpoint);
            return ValueTask.FromResult<Stream>(new WireStream(_response, Requests));
        });

        private sealed class WireStream(byte[] response, ConcurrentQueue<string> requests) : MemoryStream(response, writable: false)
        {
            public override bool CanSeek => false;
            public override bool CanWrite => true;

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                requests.Enqueue(Encoding.ASCII.GetString(buffer.Span));
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class FakeTransport : HttpMessageHandler
    {
        public ConcurrentQueue<(string Address, HttpMethod Method)> Requests { get; } = new();
        public bool RejectOld { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Enqueue((request.RequestUri!.AbsoluteUri, request.Method));
            var authorized = request.Headers.Authorization?.Parameter is NewSecret
                || request.Headers.Authorization?.Parameter is OldSecret && !RejectOld;
            return Task.FromResult(authorized ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("verified") }
                : new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }
    }
}
