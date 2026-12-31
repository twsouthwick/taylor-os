using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.WebUtilities;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Accounts;
using TayOs.Plugins;
using TayOs.Provider.GitHub;
using TayOs.Services;
using TayOs.Tasks;
using TayOs.Testing.Fakes;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class ConnectedAccountOAuthTests
{
    private const string SyntheticAccess = "contacts.read";
    private const string UnregisteredAccess = "unregistered.read";
    private static readonly Guid Saved = Guid.NewGuid();
    private static readonly Uri ProfileEndpoint = new("https://profile.example.test/me");
    private const string CustomConnect = "/auth/accounts/custom/connect";
    private const string TokenJson = """{"access_token":"example-access","refresh_token":"example-refresh","expires_in":3600,"token_type":"bearer","scope":"identity, contacts.read, calendar.read","account":"token-account"}""";

    [Fact]
    public async Task CustomEndpointSuppliesTheIdentityAndOnlySelectedCommaDelimitedScopesAreSaved()
    {
        // Arrange
        var stores = new OwnerStores();
        var ownerId = Guid.NewGuid();
        var grants = new OAuthGrants(stores[ownerId]);
        var clock = new FakeTimeProvider();
        var registration = CustomRegistration(new((_, profile) => profile is { } json
            ? new(json.GetProperty("id").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture), json.GetProperty("login").GetString()!) : null)
        {
            Endpoint = ProfileEndpoint,
            Headers = new Dictionary<string, string> { ["X-Api-Version"] = "1", ["Accept"] = "application/vnd.example+json" },
        });
        using var transport = new ScriptedHttpHandler(JsonResponse(TokenJson), JsonResponse("""{"id":1234,"login":"sample"}"""));
        await using var test = await StartCustomAsync(stores, clock, registration, transport);
        using var owner = await test.SignInAsync(ownerId);
        var selected = new ConnectedAccountAccess(SyntheticAccess);
        var challenge = await test.BeginAsync(owner, CustomConnect, selected, ["identity", "contacts.read"]);

        // Act
        var location = await owner.CallbackAsync(challenge.CallbackUrl("code"));

        // Assert
        Assert.Equal("/connections/accounts?accounts=connected", location);
        Assert.Equal(new StoredGrant(Saved, new("1234", "sample"),
            new("example-access", "example-refresh", clock.GetUtcNow().AddHours(1), registration.ClientId), selected),
            Assert.Single(grants.Accounts).Value);
        Assert.Collection(transport.Requests,
            request =>
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.False(request.Headers.Contains("X-Api-Version"));
                Assert.Equal("application/json", Assert.Single(request.Headers.Accept).MediaType);
            },
            request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(ProfileEndpoint, request.RequestUri);
                Assert.Null(request.Body);
                Assert.Equal("Bearer example-access", request.Headers.Authorization?.ToString());
                Assert.Equal("application/vnd.example+json", Assert.Single(request.Headers.Accept).MediaType);
                Assert.Equal("1", Assert.Single(request.Headers.GetValues("X-Api-Version")));
            });
    }

    [Theory]
    [InlineData("token-account", "connected")]
    [InlineData(null, "failed")]
    [InlineData("invalid account", "failed")]
    public async Task TokenOnlyProfileSavesOnlyAValidIdentityWithoutAProfileRequest(string? id, string outcome)
    {
        // Arrange
        var stores = new OwnerStores();
        var ownerId = Guid.NewGuid();
        var grants = new OAuthGrants(stores[ownerId]);
        using var transport = new ScriptedHttpHandler(JsonResponse(TokenJson));
        var registration = CustomRegistration(new((token, profile) => profile is null
            && token.GetProperty("account").GetString() == "token-account" && id is not null ? new(id, "bad\nname") : null));
        await using var test = await StartCustomAsync(stores, new FakeTimeProvider(), registration, transport);
        using var owner = await test.SignInAsync(ownerId);
        var challenge = await test.BeginAsync(owner, CustomConnect);

        // Act
        var location = await owner.CallbackAsync(challenge.CallbackUrl("code"));

        // Assert
        Assert.Equal($"/connections/accounts?accounts={outcome}", location);
        Assert.Single(transport.Requests);
        if (outcome == "connected")
            Assert.Equal(new ProviderAccount(id!, "Connected account"), Assert.Single(grants.Accounts).Value.Profile);
        else
            Assert.Empty(grants.Accounts);
    }

    [Theory]
    [InlineData("malformed JSON")]
    [InlineData("oversized response")]
    [InlineData("timeout")]
    public async Task UnusableProfileResponsesCannotSaveAGrant(string failure)
    {
        // Arrange
        var stores = new OwnerStores();
        var ownerId = Guid.NewGuid();
        var grants = new OAuthGrants(stores[ownerId]);
        var clock = new FakeTimeProvider();
        using var transport = new ScriptedHttpHandler(async (request, ct) =>
        {
            if (request.Method == HttpMethod.Post)
                return JsonResponse(TokenJson);
            if (failure == "timeout")
            {
                clock.Advance(TimeSpan.FromSeconds(16));
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            return failure == "oversized response"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new string('a', 1024 * 1024)) }
                : JsonResponse("not JSON");
        });
        var registration = CustomRegistration(new((_, _) => throw new InvalidOperationException("Unexpected profile read."))
            { Endpoint = ProfileEndpoint });
        await using var test = await StartCustomAsync(stores, clock, registration, transport);
        using var owner = await test.SignInAsync(ownerId);
        var challenge = await test.BeginAsync(owner, CustomConnect);

        // Act
        var location = await owner.CallbackAsync(challenge.CallbackUrl("code"));

        // Assert
        Assert.Equal("/connections/accounts?accounts=failed", location);
        Assert.Equal(2, transport.Requests.Count);
        Assert.Empty(grants.Accounts);
    }

    [Theory]
    [InlineData("refresh_token")]
    [InlineData("expires_in")]
    public async Task CustomProfileIsNotReadWhenRequiredTokenFieldsAreMissing(string field)
    {
        // Arrange
        var stores = new OwnerStores();
        var ownerId = Guid.NewGuid();
        var grants = new OAuthGrants(stores[ownerId]);
        var token = System.Text.Json.Nodes.JsonNode.Parse(TokenJson)!.AsObject();
        token.Remove(field);
        using var transport = new ScriptedHttpHandler(JsonResponse(token.ToJsonString()));
        var registration = CustomRegistration(new((_, _) => throw new InvalidOperationException("Unexpected profile read.")));
        await using var test = await StartCustomAsync(stores, new FakeTimeProvider(), registration, transport);
        using var owner = await test.SignInAsync(ownerId);
        var challenge = await test.BeginAsync(owner, CustomConnect);

        // Act
        var location = await owner.CallbackAsync(challenge.CallbackUrl("code"));

        // Assert
        Assert.Equal("/connections/accounts?accounts=failed", location);
        Assert.Single(transport.Requests);
        Assert.Empty(grants.Accounts);
    }

    [Theory]
    [InlineData("/relative", null)]
    [InlineData("http://profile.example.test/me", null)]
    [InlineData("https://profile.example.test/me", "authorization")]
    [InlineData("https://profile.example.test/me", "Host")]
    [InlineData("https://profile.example.test/me", "Cookie")]
    [InlineData("https://profile.example.test/me", "X-Forwarded-Host")]
    public async Task UnsafeProfileRegistrationFailsBeforeTheHostStarts(string endpoint, string? header)
    {
        // Arrange
        var registration = CustomRegistration(new((_, _) => null)
        {
            Endpoint = new Uri(endpoint, UriKind.RelativeOrAbsolute),
            Headers = header is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [header] = "test" },
        });
        var stores = new OwnerStores();
        var clock = new FakeTimeProvider();
        using var transport = new ScriptedHttpHandler();

        // Act
        var exception = await Record.ExceptionAsync(async () =>
        {
            await using var test = await StartCustomAsync(stores, clock, registration, transport);
        });

        // Assert
        var error = Assert.IsType<InvalidOperationException>(exception);
        Assert.Contains("OAuth profile", error.Message);
        Assert.Empty(transport.Requests);
    }

    private static AccountProviderRegistration CustomRegistration(OAuthAccountProfile profile) =>
        new(new("custom", "Custom"), "test-client", "test-secret", "https://auth.example.test/authorize",
            "https://auth.example.test/token", "", ["identity"], new Dictionary<string, string>())
        { Profile = profile, GrantedScopeDelimiter = ',' };

    private static Task<ConnectedAccountTestHost> StartCustomAsync(OwnerStores stores, FakeTimeProvider clock,
        AccountProviderRegistration registration, HttpMessageHandler transport) =>
        ConnectedAccountTestHost.StartAsync(stores, clock, configure: builder => builder
            .AddAccountAccessArea(new(SyntheticAccess, "Read contacts", "See saved contacts."))
            .AddAccountScopes("custom", SyntheticAccess, ["contacts.read"], typeof(IInboxChangesFeature))
            .AddAccountScopes("custom", CalendarAccountAccess.ReadId, ["calendar.read"], typeof(ICalendarReadFeature)),
            customOAuth: registration, backchannel: transport);

    private static HttpResponseMessage JsonResponse(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body) };

    [Theory]
    [InlineData("graph", "accounts.example.test", true, HttpStatusCode.NotFound)]
    [InlineData("google", "wrong.example.test", true, HttpStatusCode.BadRequest)]
    [InlineData("google", "accounts.example.test", false, HttpStatusCode.BadRequest)]
    public async Task ConnectRejectsDisabledProviderWrongOriginAndMissingAntiforgery(
        string provider, string host, bool includeAntiforgery, HttpStatusCode expected)
    {
        // Arrange
        var store = new OwnerStores();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider());
        using var owner = await test.SignInAsync(Guid.NewGuid());
        var path = $"/auth/accounts/{provider}/connect";

        // Act
        using var response = await owner.PostAsync(path, includeAntiforgery: includeAntiforgery, host: host);

        // Assert
        Assert.Equal(expected, response.StatusCode);
        Assert.Empty(store.ReceivedCalls());
    }

    [Theory]
    [InlineData("mail.write", "calendar.write", "Mail.Read Mail.ReadWrite Calendars.Read Calendars.ReadWrite")]
    [InlineData("mail.read", "0", "Mail.Read")]
    [InlineData("0", "calendar.read", "Calendars.Read")]
    public async Task ConnectRequestsExactlyTheScopesForTheNativeAreaChoices(string mail, string calendar, string expected)
    {
        // Arrange
        await using var test = await ConnectedAccountTestHost.StartAsync(new OwnerStores(), new FakeTimeProvider(), "graph");
        using var owner = await test.SignInAsync(Guid.NewGuid());
        var form = new FormUrlEncodedContent([new("__RequestVerificationToken", owner.Session.AntiforgeryToken),
            new("access.mail.read", mail), new("access.calendar.read", calendar)]);

        // Act
        using var response = await owner.SendAsync(HttpMethod.Post, "/auth/accounts/graph/connect", form);

        // Assert
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var destination = Assert.IsType<Uri>(response.Headers.Location);
        Assert.Equal(test.Registration.Provider.AuthorizationEndpoint, destination.GetLeftPart(UriPartial.Path));
        var actual = QueryHelpers.ParseQuery(destination.Query)["scope"].ToString().Split(' ');
        Assert.Equal(test.Registration.Provider.SignInScopes.Concat(expected.Split(' ')).Order(), actual.Order());
    }

    [Theory]
    [InlineData("graph", true)]
    [InlineData("graph", false)]
    [InlineData("google", false)]
    public async Task ConnectWithNoAccessReturnsToTheSelection(string provider, bool includeNativeFields)
    {
        // Arrange
        await using var test = await ConnectedAccountTestHost.StartAsync(new OwnerStores(), new FakeTimeProvider(), provider);
        using var owner = await test.SignInAsync(Guid.NewGuid());
        List<KeyValuePair<string, string>> fields = [new("__RequestVerificationToken", owner.Session.AntiforgeryToken)];
        if (includeNativeFields)
        {
            fields.Add(new("access.mail.read", "0"));
            fields.Add(new("access.calendar.read", "0"));
        }
        var form = new FormUrlEncodedContent(fields);
        var path = $"/auth/accounts/{provider}/connect";

        // Act
        using var response = await owner.SendAsync(HttpMethod.Post, path, form);

        // Assert
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/connections/accounts?accounts=select-access", response.Headers.Location?.OriginalString);
    }

    [Theory]
    [InlineData("access.mail.read", "calendar.read")]
    [InlineData("access.calendar.read", "calendar.write")]
    [InlineData("access", "MAIL.READ")]
    [InlineData("access", "calendar.write")]
    public async Task ConnectRejectsInvalidAreaChoices(string field, string choice)
    {
        // Arrange
        await using var test = await ConnectedAccountTestHost.StartAsync(new OwnerStores(), new FakeTimeProvider());
        using var owner = await test.SignInAsync(Guid.NewGuid());
        var form = new FormUrlEncodedContent([new("__RequestVerificationToken", owner.Session.AntiforgeryToken), new(field, choice)]);

        // Act
        using var response = await owner.SendAsync(HttpMethod.Post, "/auth/accounts/google/connect", form);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("connected", true)]
    [InlineData("denied", true)]
    [InlineData("denied", false)]
    [InlineData("failed", true)]
    public async Task ContextualCallbackKeepsTheSetupDestinationWithoutExpandingTheGrant(string outcome, bool correlation)
    {
        // Arrange
        var stores = new OwnerStores();
        var ownerId = Guid.NewGuid();
        var grants = new OAuthGrants(stores[ownerId]);
        await using var test = await ConnectedAccountTestHost.StartAsync(stores, new FakeTimeProvider(), "graph");
        using var owner = await test.SignInAsync(ownerId);
        using var response = await owner.SendAsync(HttpMethod.Post, "/auth/accounts/graph/connect",
            new FormUrlEncodedContent([new("__RequestVerificationToken", owner.Session.AntiforgeryToken),
                new("setup", "1"), new("intent", "calendar"), new("returnTo", "calendar"),
                new("access.mail.read", "0"), new("access.calendar.read", "calendar.read")]));
        var challenge = test.ReadChallenge(response, test.Registration.Provider.SignInScopes.Concat(["Calendars.Read"]));
        var callback = outcome switch
        {
            "connected" => test.Authorize(challenge, test.Provider.Seed(ownerId, "synthetic", "Synthetic account"),
                "success", scope: "Calendars.Read Mail.ReadWrite"),
            "denied" => QueryHelpers.AddQueryString(challenge.Path, new Dictionary<string, string?>
                { ["state"] = challenge.State, ["error"] = "access_denied" }),
            _ => challenge.CallbackUrl("no-fake-code"),
        };

        // Act
        var location = await owner.CallbackAsync(callback, includeCorrelation: correlation);

        // Assert
        Assert.Equal(correlation ? $"/connections/accounts/add?accounts={outcome}&intent=calendar&returnTo=calendar" : "/connections/accounts?accounts=failed",
            location);
        if (outcome == "connected")
        {
            Assert.Equal(CalendarAccountAccess.Read, Assert.Single(grants.Accounts).Value.Access);
        }
        else
        {
            Assert.Empty(grants.Accounts);
            if (outcome == "denied")
                Assert.Equal(0, test.Provider.ExchangeAttempts);
        }
    }

    [Theory]
    [InlineData(null, false, "/connections/accounts/add?accounts=connected")]
    [InlineData(null, true, "/connections/accounts/fixture?accounts=connected")]
    [InlineData("", false, "/connections/accounts/add?accounts=connected&returnTo=")]
    [InlineData("connections/accounts", true, "/connections/accounts/add?accounts=connected&returnTo=connections%2Faccounts")]
    [InlineData("settings/connections/accounts", true, "/connections/accounts/add?accounts=connected&returnTo=connections%2Faccounts")]
    public async Task GenericSetupReturnsToTheNewAccountOnlyWhenStartedFromTheChooser(string? returnTo, bool chooser, string expected)
    {
        // Arrange
        var stores = new OwnerStores();
        var ownerId = Guid.NewGuid();
        await using var test = await ConnectedAccountTestHost.StartAsync(stores, new FakeTimeProvider(), "graph");
        using var owner = await test.SignInAsync(ownerId);
        List<KeyValuePair<string, string>> fields =
            [new("__RequestVerificationToken", owner.Session.AntiforgeryToken), new("setup", "1"), new("access.mail.read", "mail.read")];
        if (returnTo is not null)
            fields.Add(new("returnTo", returnTo));
        if (chooser)
            fields.Add(new("fromChooser", "true"));
        using var response = await owner.SendAsync(HttpMethod.Post, "/auth/accounts/graph/connect", new FormUrlEncodedContent(fields));
        var challenge = test.ReadChallenge(response, test.Registration.Provider.SignInScopes.Concat(["Mail.Read"]));
        stores[ownerId].SaveGrantAsync(null, Arg.Any<ProviderAccount>(), Arg.Any<DelegatedTokens>(), default,
            MailAccountAccess.Read).ReturnsForAnyArgs(new ConnectedAccountSave("connected", Saved) { Alias = "fixture" });
        var profile = test.Provider.Seed(ownerId, "synthetic", "Synthetic account");
        var callback = test.Authorize(challenge, profile, "connected");

        // Act
        var location = await owner.CallbackAsync(callback);

        // Assert
        Assert.Equal(expected, location);
    }

    [Fact]
    public async Task ContextualReconnectDenialReturnsToTheSameOwnerAccountForRetry()
    {
        // Arrange
        var stores = new OwnerStores();
        var ownerId = Guid.NewGuid();
        var alias = Guid.NewGuid().ToString("N");
        await using var test = await ConnectedAccountTestHost.StartAsync(stores, new FakeTimeProvider(), "graph");
        using var owner = await test.SignInAsync(ownerId);
        stores[ownerId].GetReconnectTargetAsync(alias, Arg.Any<CancellationToken>()).Returns(new ReconnectTarget(alias, Saved));
        using var response = await owner.SendAsync(HttpMethod.Post, $"/auth/accounts/graph/reconnect/{alias}",
            new FormUrlEncodedContent([new("__RequestVerificationToken", owner.Session.AntiforgeryToken),
                new("setup", "1"), new("intent", "calendar"), new("returnTo", "calendar"),
                new("access.mail.read", "mail.read"), new("access.calendar.read", "calendar.read")]));
        var challenge = test.ReadChallenge(response, test.Registration.Provider.SignInScopes.Concat(["Mail.Read", "Calendars.Read"]));
        var callback = QueryHelpers.AddQueryString(challenge.Path, new Dictionary<string, string?>
            { ["state"] = challenge.State, ["error"] = "access_denied" });

        // Act
        var location = await owner.CallbackAsync(callback);

        // Assert
        Assert.Equal($"/connections/accounts/add?accounts=denied&intent=calendar&returnTo=calendar&account={alias}", location);
        Assert.Equal(0, test.Provider.ExchangeAttempts);
    }

    [Theory]
    [InlineData("not-registered", "calendar")]
    [InlineData("calendar", "//outside.test")]
    [InlineData("calendar", "settings/connections/accounts/add")]
    [InlineData("calendar", "connections/accounts/add")]
    [InlineData("calendar", "mail/analysis?returnTo=https://outside.test")]
    public async Task TamperedContextDoesNotStartProviderAuthorization(string intent, string returnTo)
    {
        // Arrange
        var stores = new OwnerStores();
        await using var test = await ConnectedAccountTestHost.StartAsync(stores, new FakeTimeProvider(), "graph");
        using var owner = await test.SignInAsync(Guid.NewGuid());
        var form = new FormUrlEncodedContent([new("__RequestVerificationToken", owner.Session.AntiforgeryToken),
            new("setup", "1"), new("intent", intent), new("returnTo", returnTo), new("access.calendar.read", "calendar.read")]);

        // Act
        using var response = await owner.SendAsync(HttpMethod.Post, "/auth/accounts/graph/connect", form);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Empty(stores.ReceivedCalls());
    }

    [Theory]
    [InlineData("wrong origin")]
    [InlineData("missing correlation")]
    [InlineData("tampered state")]
    [InlineData("changed session")]
    [InlineData("revoked session")]
    [InlineData("expired state")]
    public async Task InvalidCallbackIsRejectedBeforeExchange(string failure)
    {
        // Arrange
        var store = new OwnerStores();
        var clock = new FakeTimeProvider();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, clock);
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        using var otherSession = await test.SignInAsync(ownerId);
        var start = await test.BeginAsync(owner, "/auth/accounts/google/connect");
        var mailbox = test.Provider.Seed(ownerId, "synthetic-subject", "synthetic mailbox");
        var callback = test.Authorize(start, mailbox, "synthetic-code");
        var requester = owner;
        var host = "accounts.example.test";
        var includeCorrelation = true;
        switch (failure)
        {
            case "wrong origin":
                host = "wrong.example.test";
                break;
            case "missing correlation":
                includeCorrelation = false;
                break;
            case "tampered state":
                callback = start.CallbackUrl("synthetic-code", state: start.State + "invalid");
                break;
            case "changed session":
                owner.CopyCorrelationTo(otherSession);
                requester = otherSession;
                break;
            case "revoked session":
                await test.Sessions.RemoveAsync(owner.Session.SessionId);
                break;
            case "expired state":
                clock.Advance(ConnectedAccountOAuth.FlowLifetime);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(failure));
        }

        // Act
        var result = await requester.CallbackAsync(callback, host: host, includeCorrelation: includeCorrelation);

        // Assert
        if (failure == "changed session")
            Assert.NotEqual(owner.Session.SessionId, requester.Session.SessionId);
        Assert.Equal("/connections/accounts?accounts=failed", result);
        Assert.Equal(0, test.Provider.ExchangeAttempts);
        Assert.Empty(store.ReceivedCalls());
    }

    [Theory]
    [InlineData("graph")]
    [InlineData("google")]
    public async Task ReconnectingReplacesTheSignedInOwnersGrantWithTheAuthorizedIdentityAndAccess(string provider)
    {
        // Arrange
        var store = new OwnerStores();
        var clock = new FakeTimeProvider();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, clock, provider);
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        using var other = await test.SignInAsync(Guid.NewGuid());
        var mailbox = test.Provider.Seed(ownerId, "provider-subject", "shared@example.test");
        var target = new ReconnectTarget(Guid.NewGuid().ToString("N"), Guid.NewGuid());
        var grants = new OAuthGrants(store[ownerId]);
        var otherGrants = new OAuthGrants(store[other.Session.OwnerId]);
        grants.Seed(target);
        var profile = new ProviderAccount("provider-subject", "shared@example.test");
        var tokens = new DelegatedTokens("synthetic-access-reconnect", "synthetic-refresh-reconnect",
            clock.GetUtcNow().AddHours(1), test.Registration.Provider.ClientId);
        var path = $"/auth/accounts/{provider}/reconnect/{target.Id}";
        var start = await test.BeginAsync(owner, path);
        var callback = test.Authorize(start, mailbox, "reconnect");

        // Act
        var location = await owner.CallbackAsync(callback);

        // Assert
        Assert.Equal("/connections/accounts?accounts=reconnected", location);
        Assert.Equal(KeyValuePair.Create(target.Id, new StoredGrant(Saved, profile, tokens, test.SupportedAccess)), Assert.Single(grants.Accounts));
        Assert.Empty(otherGrants.Accounts);
        var session = await owner.ReadSessionAsync();
        Assert.Equal(owner.Session.SessionId, session.SessionId);
        Assert.Equal(ownerId, session.OwnerId);
    }

    [Theory]
    [InlineData("graph")]
    [InlineData("google")]
    public async Task ReconnectingRejectsAnAccountOwnedBySomeoneElse(string provider)
    {
        // Arrange
        var store = new OwnerStores();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider(), provider);
        using var requester = await test.SignInAsync(Guid.NewGuid());
        var target = new ReconnectTarget(Guid.NewGuid().ToString("N"), Guid.NewGuid());
        var grants = new OAuthGrants(store[Guid.NewGuid()]);
        grants.Seed(target);
        var path = $"/auth/accounts/{provider}/reconnect/{target.Id}";

        // Act
        using var response = await requester.PostAsync(path, access: test.SupportedAccess);

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("graph", null, "Mail.Read Mail.ReadWrite Calendars.Read Calendars.ReadWrite Tasks.Read Tasks.ReadWrite")]
    [InlineData("graph", "calendar.read", "Calendars.Read")]
    [InlineData("graph", "mail.write", "Mail.Read Mail.ReadWrite")]
    [InlineData("graph", "tasks.read", "Tasks.Read")]
    [InlineData("graph", "tasks.read,tasks.write", "Tasks.Read Tasks.ReadWrite")]
    [InlineData("google", null,
        "https://www.googleapis.com/auth/gmail.readonly https://www.googleapis.com/auth/gmail.modify https://www.googleapis.com/auth/calendar.readonly "
        + "https://www.googleapis.com/auth/tasks.readonly https://www.googleapis.com/auth/tasks")]
    [InlineData("google", "calendar.read", "https://www.googleapis.com/auth/calendar.readonly")]
    [InlineData("google", "mail.write", "https://www.googleapis.com/auth/gmail.readonly https://www.googleapis.com/auth/gmail.modify")]
    [InlineData("google", "tasks.read", "https://www.googleapis.com/auth/tasks.readonly")]
    [InlineData("google", "tasks.read,tasks.write", "https://www.googleapis.com/auth/tasks.readonly https://www.googleapis.com/auth/tasks")]
    public async Task RequestedScopesMatchTheProviderAndSelection(string provider, string? selected, string expected)
    {
        // Arrange
        await using var test = await ConnectedAccountTestHost.StartAsync(new OwnerStores(), new FakeTimeProvider(), provider);
        using var owner = await test.SignInAsync(Guid.NewGuid());
        var signIn = provider == "graph" ? new[] { "openid", "profile", "email", "offline_access" } : ["openid", "profile", "email"];
        var path = $"/auth/accounts/{provider}/connect";
        var access = selected is null ? test.SupportedAccess : new ConnectedAccountAccess(selected.Split(','));
        string[] expectedScopes = [.. signIn, .. expected.Split(' ')];

        // Act
        using var response = await owner.PostAsync(path, access: access);

        // Assert
        test.ReadChallenge(response, expectedScopes);
    }

    [Theory]
    [InlineData("0", "Mail.Read", "mail.read")]
    [InlineData("tasks.read", "Mail.Read Tasks.Read", "mail.read,tasks.read")]
    [InlineData("tasks.write", "Mail.Read Tasks.Read Tasks.ReadWrite", "mail.read,tasks.read,tasks.write")]
    public async Task ChangeAccessCanAddOrRemoveTasksWithoutChangingMail(string choice, string requested, string expected)
    {
        // Arrange
        var store = new OwnerStores();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider(), "graph");
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        var target = new ReconnectTarget(Guid.NewGuid().ToString("N"), Guid.NewGuid());
        var grants = new OAuthGrants(store[ownerId]);
        grants.Seed(target);

        var path = $"/auth/accounts/graph/reconnect/{target.Id}";
        using var response = await owner.SendAsync(HttpMethod.Post, path, new FormUrlEncodedContent(
            [new("__RequestVerificationToken", owner.Session.AntiforgeryToken), new("access.mail.read", "mail.read"), new("access.tasks.read", choice)]));
        var start = test.ReadChallenge(response,
            [.. test.Registration.Provider.SignInScopes, .. requested.Split(' ')]);
        var profile = test.Provider.Seed(ownerId, "provider-subject", "synthetic");
        // Earlier provider consent may still appear in the token response after the owner turns Tasks off.
        var returned = choice == "tasks.read" ? "Mail.Read Tasks.Read" : "Mail.Read https://graph.microsoft.com/Tasks.ReadWrite";
        var callback = test.Authorize(start, profile, "tasks-access", scope: returned);

        // Act
        var location = await owner.CallbackAsync(callback);

        // Assert
        Assert.Equal("/connections/accounts?accounts=reconnected", location);
        Assert.Equal(new ConnectedAccountAccess(expected.Split(',')), grants.Accounts[target.Id].Access);
    }

    [Fact]
    public void ScopesComeOnlyFromRegisteredComponents()
    {
        // Arrange
        using var services = BuildMailScopeServices();
        var scopes = new ConnectedAccountScopes(services.GetRequiredService<IOptions<ConnectedAccountScopeOptions>>());
        var registration = new AccountProviderRegistration(TestAccountProviders.GraphKind,
            "client", "secret", "https://example.test/authorize", "https://example.test/token", "https://example.test/userinfo",
            ["openid"], new Dictionary<string, string>());

        // Act
        var requested = scopes.Requested(registration, MailAccountAccess.Read);

        // Assert
        Assert.Equal(["openid", "Mail.Read"], requested);
    }

    [Fact]
    public void SupportedAccessIncludesOnlyTheRegisteredAreaForTheProvider()
    {
        // Arrange
        using var services = BuildMailScopeServices();
        var scopes = new ConnectedAccountScopes(services.GetRequiredService<IOptions<ConnectedAccountScopeOptions>>());

        // Act
        var supported = scopes.Supported("graph");

        // Assert
        Assert.Equal(MailAccountAccess.Read, supported);
    }

    [Fact]
    public void ATokenWithoutScopesGrantsTheSelectedRegisteredAccess()
    {
        // Arrange
        using var services = BuildMailScopeServices();
        var scopes = new ConnectedAccountScopes(services.GetRequiredService<IOptions<ConnectedAccountScopeOptions>>());
        using var omitted = System.Text.Json.JsonDocument.Parse("{}");

        // Act
        var granted = scopes.Granted(omitted.RootElement, "graph", MailAccountAccess.Read);

        // Assert
        Assert.Equal(MailAccountAccess.Read, granted);
    }

    private static ServiceProvider BuildMailScopeServices()
    {
        var services = new ServiceCollection();
        services.AddOptions<ConnectedAccountScopeOptions>();
        services.Configure<ConnectedAccountScopeOptions>(options =>
        {
            options.RegisterAccessArea(TestAccountProviders.MailRead);
            options.Add(ConnectedAccountProviders.Graph, MailAccountAccess.ReadId, ["Mail.Read"], [typeof(IInboxChangesFeature)]);
        });
        return services.BuildServiceProvider();
    }

    private static ServiceProvider BuildCustomScopeServices()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.TayOs.AddAccountScopes("custom", SyntheticAccess, ["read"], includesWriteAccess: true, typeof(IInboxChangesFeature))
            .AddAccountScopes("other", SyntheticAccess, ["read"], typeof(IInboxChangesFeature))
            .AddAccountScopes("custom", UnregisteredAccess, ["read"], typeof(IMessageLinkFeature))
            .AddAccountAccessArea(new(SyntheticAccess, "Read contacts", "See saved contacts."))
            .AddAccountScopeNormalizer("custom", scope => scope == "urn:custom:read" ? "read" : scope);
        return builder.Services.BuildServiceProvider();
    }

    [Fact]
    public void AProviderAdvertisesOnlyRegisteredAccessRegardlessOfRegistrationOrder()
    {
        // Arrange
        using var services = BuildCustomScopeServices();
        var scopes = new ConnectedAccountScopes(services.GetRequiredService<IOptions<ConnectedAccountScopeOptions>>());

        // Act
        var supported = scopes.Supported("custom");

        // Assert
        Assert.Equal(new ConnectedAccountAccess(SyntheticAccess), supported);
    }

    [Fact]
    public void AProviderAdvertisesWriteAccessEvenWhenTheAreaIsRegisteredLater()
    {
        // Arrange
        using var services = BuildCustomScopeServices();
        var scopes = new ConnectedAccountScopes(services.GetRequiredService<IOptions<ConnectedAccountScopeOptions>>());

        // Act
        var areas = scopes.Areas("custom").ToArray();

        // Assert
        Assert.True(Assert.Single(areas).IncludesWriteAccess);
    }

    [Theory]
    [InlineData("custom", SyntheticAccess + "," + UnregisteredAccess, SyntheticAccess)]
    [InlineData("other", SyntheticAccess, "")]
    [InlineData("custom", "mail.read", "")]
    public void ProviderNormalizersApplyOnlyToSelectedRegisteredAccessRegardlessOfRegistrationOrder(
        string provider, string selected, string expected)
    {
        // Arrange
        using var services = BuildCustomScopeServices();
        var scopes = new ConnectedAccountScopes(services.GetRequiredService<IOptions<ConnectedAccountScopeOptions>>());
        using var response = System.Text.Json.JsonDocument.Parse("""{"scope":"urn:custom:read"}""");
        var access = new ConnectedAccountAccess(selected.Split(','));

        // Act
        var grant = scopes.Granted(response.RootElement, provider, access);

        // Assert
        Assert.Equal(new ConnectedAccountAccess(expected.Split(',', StringSplitOptions.RemoveEmptyEntries)), grant);
    }

    [Theory]
    [InlineData(SyntheticAccess, typeof(IInboxChangesFeature), true)]
    [InlineData(UnregisteredAccess, typeof(IMessageLinkFeature), false)]
    public void OnlyRegisteredAccessCanAllowItsMappedFeatures(string access, Type feature, bool expected)
    {
        // Arrange
        using var services = BuildCustomScopeServices();
        var scopes = new ConnectedAccountScopes(services.GetRequiredService<IOptions<ConnectedAccountScopeOptions>>());

        // Act
        var allowed = scopes.Allows("custom", new(access), feature);

        // Assert
        Assert.Equal(expected, allowed);
    }

    [Theory]
    [InlineData("read:user,notifications", "github.activity,notifications.read")]
    [InlineData("notifications, read:user ,repo", "github.activity,notifications.read,github.private-repos")]
    [InlineData("read:user", "github.activity")]
    [InlineData("read:user notifications", "")]
    public void GitHubGrantsOnlyTheAreasWhoseCommaSeparatedScopesWereReturned(string returned, string expected)
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        builder.TayOs.AddGitHub();
        using var services = builder.Services.BuildServiceProvider();
        var scopes = new ConnectedAccountScopes(services.GetRequiredService<IOptions<ConnectedAccountScopeOptions>>());
        var selected = scopes.Supported("github");
        using var response = System.Text.Json.JsonDocument.Parse(
            System.Text.Json.JsonSerializer.Serialize(new { scope = returned }));

        // Act
        var granted = scopes.Granted(response.RootElement, "github", selected, ',');

        // Assert
        Assert.Equal(new ConnectedAccountAccess(expected.Split(',', StringSplitOptions.RemoveEmptyEntries)), granted);
    }

    [Fact]
    public void GitHubTasksConsentDoesNotGrantUnselectedAreasEvenWhenTheTokenHasRepositoryScope()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        builder.TayOs.AddTasks().AddGitHub();
        using var services = builder.Services.BuildServiceProvider();
        var scopes = new ConnectedAccountScopes(services.GetRequiredService<IOptions<ConnectedAccountScopeOptions>>());
        using var response = System.Text.Json.JsonDocument.Parse("""{"scope":"read:user,repo"}""");

        // Act
        var granted = scopes.Granted(response.RootElement, "github", TasksAccountAccess.Read, ',');

        // Assert
        Assert.Equal(TasksAccountAccess.Read, granted);
    }

    [Theory]
    [InlineData(typeof(ITaskReadFeature), true)]
    [InlineData(typeof(ITaskWriteFeature), false)]
    public void GitHubTasksReadConsentAllowsOnlyTheReadFeature(Type feature, bool expected)
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        builder.TayOs.AddTasks().AddGitHub();
        using var services = builder.Services.BuildServiceProvider();
        var scopes = new ConnectedAccountScopes(services.GetRequiredService<IOptions<ConnectedAccountScopeOptions>>());
        using var response = System.Text.Json.JsonDocument.Parse("""{"scope":"read:user,repo"}""");
        var grant = scopes.Granted(response.RootElement, "github", TasksAccountAccess.Read, ',');

        // Act
        var allowed = scopes.Allows("github", grant, feature);

        // Assert
        Assert.Equal(expected, allowed);
    }

    private static Task<ConnectedAccountTestHost> StartGoogleWithContactsAsync(OwnerStores store) =>
        ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider(), configure: builder => builder
            .AddAccountAccessArea(new(SyntheticAccess, "Read contacts", "See saved contacts."))
            .AddAccountScopes("google", SyntheticAccess, ["test.contacts"], typeof(IInboxChangesFeature)));

    [Theory]
    [InlineData(UnregisteredAccess)]
    [InlineData(SyntheticAccess + ",mail.read")]
    public async Task OAuthRejectsUnknownAndCombinedFormValues(string access)
    {
        // Arrange
        await using var test = await StartGoogleWithContactsAsync(new OwnerStores());
        using var owner = await test.SignInAsync(Guid.NewGuid());
        var form = new FormUrlEncodedContent([new("__RequestVerificationToken", owner.Session.AntiforgeryToken), new("access", access)]);

        // Act
        using var response = await owner.SendAsync(HttpMethod.Post, "/auth/accounts/google/connect", form);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task OAuthSavesTheSelectedRegisteredArea()
    {
        // Arrange
        var extra = new ConnectedAccountAccess(SyntheticAccess);
        const string path = "/auth/accounts/google/connect";
        var store = new OwnerStores();
        await using var test = await StartGoogleWithContactsAsync(store);
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        var grants = new OAuthGrants(store[ownerId]);
        var mailbox = test.Provider.Seed(ownerId, "provider-subject", "contact@example.test");
        var start = await test.BeginAsync(owner, path, extra, ["openid", "profile", "email", "test.contacts"]);
        var callback = test.Authorize(start, mailbox, "contacts", scope: "openid test.contacts https://www.googleapis.com/auth/gmail.readonly");

        // Act
        var location = await owner.CallbackAsync(callback);

        // Assert
        Assert.Equal("/connections/accounts?accounts=connected", location);
        Assert.Equal(extra, Assert.Single(grants.Accounts).Value.Access);
    }

    [Fact]
    public async Task PartialConsentSavesOnlyWhatWasGrantedAndAWriteScopeAlsoGrantsRead()
    {
        // Arrange
        var store = new OwnerStores();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider(), "graph");
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        var grants = new OAuthGrants(store[ownerId]);
        var mailbox = test.Provider.Seed(ownerId, "provider-subject", "both@example.test");
        var start = await test.BeginAsync(owner, "/auth/accounts/graph/connect");
        var callback = test.Authorize(start, mailbox, "partial",
            scope: "openid profile email Mail.Read https://graph.microsoft.com/Calendars.ReadWrite");

        // Act
        var location = await owner.CallbackAsync(callback);

        // Assert
        Assert.Equal("/connections/accounts?accounts=connected-partial", location);
        Assert.Equal(MailAccountAccess.Read | CalendarAccountAccess.Read | CalendarAccountAccess.Write,
            Assert.Single(grants.Accounts).Value.Access);
    }

    [Fact]
    public async Task ChangeAccessDoesNotKeepPriorConsentOutsideTheSelection()
    {
        // Arrange
        var store = new OwnerStores();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider());
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        var mailbox = test.Provider.Seed(ownerId, "provider-subject", "calendar@example.test");
        var target = new ReconnectTarget(Guid.NewGuid().ToString("N"), Guid.NewGuid());
        var grants = new OAuthGrants(store[ownerId]);
        grants.Seed(target, MailAccountAccess.Write | CalendarAccountAccess.Read);
        var reconnect = await test.BeginAsync(owner, $"/auth/accounts/google/reconnect/{target.Id}", CalendarAccountAccess.Read);
        var callback = test.Authorize(reconnect, mailbox, "narrow",
            scope: "openid https://www.googleapis.com/auth/calendar.readonly https://www.googleapis.com/auth/gmail.modify");

        // Act
        var location = await owner.CallbackAsync(callback);

        // Assert
        Assert.Equal("/connections/accounts?accounts=reconnected", location);
        Assert.Equal(CalendarAccountAccess.Read, grants.Accounts[target.Id].Access);
    }

    [Fact]
    public async Task GrantWithNoUsableSelectedAccessDoesNotReachStorage()
    {
        // Arrange
        var store = new OwnerStores();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider());
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        var mailbox = test.Provider.Seed(ownerId, "synthetic-subject", "synthetic mailbox");
        var start = await test.BeginAsync(owner, "/auth/accounts/google/connect");
        var callback = test.Authorize(start, mailbox, "partial", scope: "openid email");

        // Act
        var location = await owner.CallbackAsync(callback);

        // Assert
        Assert.Equal("/connections/accounts?accounts=no-access", location);
        Assert.Equal(1, test.Provider.ExchangeAttempts);
        Assert.Empty(store.ReceivedCalls());
    }

    [Theory]
    [InlineData(nameof(AccountProviderFailure.ReconnectRequired))]
    [InlineData(nameof(AccountProviderFailure.Throttled))]
    [InlineData(nameof(AccountProviderFailure.Transient))]
    [InlineData(nameof(AccountProviderFailure.CursorExpired))]
    public async Task ProviderFailureDoesNotReplaceGrant(string failure)
    {
        // Arrange
        var store = new OwnerStores();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider());
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        var mailbox = test.Provider.Seed(ownerId, "synthetic-subject", "synthetic mailbox");
        test.Provider.SetFailure(mailbox, Enum.Parse<AccountProviderFailure>(failure));
        var target = new ReconnectTarget(Guid.NewGuid().ToString("N"), Guid.NewGuid());
        store[ownerId].GetReconnectTargetAsync(target.Id, Arg.Any<CancellationToken>()).Returns(target);
        var start = await test.BeginAsync(owner, $"/auth/accounts/google/reconnect/{target.Id}");
        var callback = test.Authorize(start, mailbox, "failed-reconnect");

        // Act
        var location = await owner.CallbackAsync(callback);

        // Assert
        Assert.Equal("/connections/accounts?accounts=failed", location);
        Assert.Equal(1, test.Provider.ExchangeAttempts);
        Assert.Single(store.ReceivedCalls()); // Only the reconnect lookup, never SaveAsync.
    }

    [Theory]
    [InlineData(true, false, HttpStatusCode.BadRequest)]
    [InlineData(false, true, HttpStatusCode.NotFound)]
    [InlineData(true, true, HttpStatusCode.Redirect)]
    public async Task RemovingAnAccountRequiresAntiforgeryAndOwnership(bool ownsAccount, bool includeAntiforgery,
        HttpStatusCode expectedStatus)
    {
        // Arrange
        var store = new OwnerStores();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider());
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        using var other = await test.SignInAsync(Guid.NewGuid());
        var grants = new OAuthGrants(store[ownerId]);
        var otherGrants = new OAuthGrants(store[other.Session.OwnerId]);
        var target = new ReconnectTarget(Guid.NewGuid().ToString("N"), Guid.NewGuid());
        var unrelated = new ReconnectTarget(Guid.NewGuid().ToString("N"), Guid.NewGuid());
        grants.Seed(target);
        otherGrants.Seed(unrelated);
        var requester = ownsAccount ? owner : other;

        // Act
        using var response = await requester.PostAsync($"/auth/accounts/remove/{target.Id}", includeAntiforgery: includeAntiforgery);

        // Assert
        Assert.Equal(expectedStatus, response.StatusCode);
        if (ownsAccount && includeAntiforgery)
        {
            Assert.Equal("/connections/accounts?accounts=removed-google", response.Headers.Location?.OriginalString);
            Assert.Empty(grants.Accounts);
        }
        else
        {
            Assert.Equal(target.Revision, Assert.Single(grants.Accounts).Value.Revision);
            Assert.True(grants.Accounts.ContainsKey(target.Id));
        }
        Assert.Equal(unrelated.Revision, Assert.Single(otherGrants.Accounts).Value.Revision);
        Assert.True(otherGrants.Accounts.ContainsKey(unrelated.Id));
        Assert.Equal(0, test.Provider.ExchangeAttempts);
    }

    private sealed class OAuthGrants
    {
        private readonly Dictionary<string, StoredGrant> _accounts = new(StringComparer.Ordinal);

        public OAuthGrants(IProviderAccountStore store)
        {
            store.GetReconnectTargetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
                _accounts.TryGetValue(call.Arg<string>(), out var grant) ? new ReconnectTarget(call.Arg<string>(), grant.Revision) : null);
            store.SaveGrantAsync(Arg.Any<ReconnectTarget?>(), Arg.Any<ProviderAccount>(), Arg.Any<DelegatedTokens>(),
                Arg.Any<CancellationToken>(), Arg.Any<ConnectedAccountAccess>()).Returns(call =>
            {
                var target = call.Arg<ReconnectTarget?>();
                if (target is not null && (!_accounts.TryGetValue(target.Id, out var previous) || previous.Revision != target.Revision))
                    return new ConnectedAccountSave("failed");

                var alias = target?.Id ?? Guid.NewGuid().ToString("N");
                _accounts[alias] = new(Saved, call.Arg<ProviderAccount>(), call.Arg<DelegatedTokens>(), call.Arg<ConnectedAccountAccess>());
                return new ConnectedAccountSave(target is null ? "connected" : "reconnected", Saved) { Alias = alias };
            });
            store.RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call => _accounts.Remove(call.Arg<string>()));
        }

        public IReadOnlyDictionary<string, StoredGrant> Accounts => _accounts;

        public void Seed(ReconnectTarget target, ConnectedAccountAccess access = default) =>
            _accounts.Add(target.Id, new(target.Revision, null, null, access));
    }

    private sealed record StoredGrant(Guid Revision, ProviderAccount? Profile, DelegatedTokens? Tokens, ConnectedAccountAccess Access);
}
