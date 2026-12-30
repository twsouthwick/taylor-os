using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.WebUtilities;
using System.Net;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class ConnectedAccountOAuthTests
{
    private const string SyntheticAccess = "contacts.read";
    private const string UnregisteredAccess = "unregistered.read";
    private static readonly Guid Saved = Guid.NewGuid();

    [Fact]
    public async Task ConnectRejectsDisabledProviderWrongOriginAndMissingAntiforgery()
    {
        var store = new OwnerStores();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider());
        using var owner = await test.SignInAsync(Guid.NewGuid());

        using var disabled = await owner.PostAsync("/auth/accounts/graph/connect");
        using var wrongOrigin = await owner.PostAsync("/auth/accounts/google/connect", host: "wrong.example.test");
        using var noAntiforgery = await owner.PostAsync("/auth/accounts/google/connect", includeAntiforgery: false);

        Assert.Equal(HttpStatusCode.NotFound, disabled.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, wrongOrigin.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, noAntiforgery.StatusCode);
        Assert.Empty(store.ReceivedCalls());
    }

    [Theory]
    [InlineData("mail.write", "calendar.write", "Mail.Read Mail.ReadWrite Calendars.Read Calendars.ReadWrite")]
    [InlineData("mail.read", "0", "Mail.Read")]
    [InlineData("0", "calendar.read", "Calendars.Read")]
    [InlineData("0", "0", "")]
    public async Task ConnectRequestsExactlyTheScopesForTheNativeAreaChoices(string mail, string calendar, string expected)
    {
        await using var test = await ConnectedAccountTestHost.StartAsync(new OwnerStores(), new FakeTimeProvider(), "graph");
        using var owner = await test.SignInAsync(Guid.NewGuid());
        using var response = await owner.SendAsync(HttpMethod.Post, "/auth/accounts/graph/connect",
            new FormUrlEncodedContent([new("__RequestVerificationToken", owner.Session.AntiforgeryToken),
                new("access.mail.read", mail), new("access.calendar.read", calendar)]));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var destination = Assert.IsType<Uri>(response.Headers.Location);
        if (expected.Length == 0)
        {
            Assert.Equal("/connections/accounts?accounts=select-access", destination.OriginalString);
        }
        else
        {
            Assert.Equal(test.Registration.Provider.AuthorizationEndpoint, destination.GetLeftPart(UriPartial.Path));
            var actual = QueryHelpers.ParseQuery(destination.Query)["scope"].ToString().Split(' ');
            Assert.Equal(test.Registration.Provider.SignInScopes.Concat(expected.Split(' ')).Order(), actual.Order());
        }
    }

    [Theory]
    [InlineData("access.mail.read", "calendar.read")]
    [InlineData("access.calendar.read", "calendar.write")]
    [InlineData("access", "MAIL.READ")]
    public async Task ConnectRejectsInvalidAreaChoices(string field, string choice)
    {
        await using var test = await ConnectedAccountTestHost.StartAsync(new OwnerStores(), new FakeTimeProvider());
        using var owner = await test.SignInAsync(Guid.NewGuid());
        using var response = await owner.SendAsync(HttpMethod.Post, "/auth/accounts/google/connect",
            new FormUrlEncodedContent([new("__RequestVerificationToken", owner.Session.AntiforgeryToken), new(field, choice)]));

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
        Assert.Equal(expected, await owner.CallbackAsync(test.Authorize(challenge, profile, "connected")));
    }

    [Fact]
    public async Task ContextualReconnectDenialReturnsToTheSameOwnerAccountForRetry()
    {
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

        Assert.Equal($"/connections/accounts/add?accounts=denied&intent=calendar&returnTo=calendar&account={alias}", await owner.CallbackAsync(callback));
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
        var stores = new OwnerStores();
        await using var test = await ConnectedAccountTestHost.StartAsync(stores, new FakeTimeProvider(), "graph");
        using var owner = await test.SignInAsync(Guid.NewGuid());
        using var response = await owner.SendAsync(HttpMethod.Post, "/auth/accounts/graph/connect",
            new FormUrlEncodedContent([new("__RequestVerificationToken", owner.Session.AntiforgeryToken),
                new("setup", "1"), new("intent", intent), new("returnTo", returnTo), new("access.calendar.read", "calendar.read")]));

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
        var store = new OwnerStores();
        var clock = new FakeTimeProvider();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, clock);
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        using var otherSession = await test.SignInAsync(ownerId);
        var start = await test.BeginAsync(owner, "/auth/accounts/google/connect");
        var mailbox = test.Provider.Seed(ownerId, "synthetic-subject", "synthetic mailbox");
        var callback = test.Authorize(start, mailbox, "synthetic-code");
        var result = failure switch
        {
            "wrong origin" => await owner.CallbackAsync(callback, host: "wrong.example.test"),
            "missing correlation" => await owner.CallbackAsync(callback, includeCorrelation: false),
            "tampered state" => await owner.CallbackAsync(start.CallbackUrl("synthetic-code", state: start.State + "invalid")),
            "changed session" => await InDifferentSessionAsync(),
            "revoked session" => await AfterRevocationAsync(),
            "expired state" => await AfterExpiryAsync(),
            _ => throw new ArgumentOutOfRangeException(nameof(failure))
        };

        Assert.Equal("/connections/accounts?accounts=failed", result);
        Assert.Equal(0, test.Provider.ExchangeAttempts);
        Assert.Empty(store.ReceivedCalls());

        async Task<string?> InDifferentSessionAsync()
        {
            Assert.NotEqual(owner.Session.SessionId, otherSession.Session.SessionId);
            owner.CopyCorrelationTo(otherSession);
            return await otherSession.CallbackAsync(callback);
        }

        async Task<string?> AfterRevocationAsync()
        {
            await test.Sessions.RemoveAsync(owner.Session.SessionId);
            return await owner.CallbackAsync(callback);
        }

        async Task<string?> AfterExpiryAsync()
        {
            clock.Advance(ConnectedAccountOAuth.FlowLifetime);
            return await owner.CallbackAsync(callback);
        }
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
        using var denied = await other.PostAsync(path, access: test.SupportedAccess);
        var start = await test.BeginAsync(owner, path);
        var callback = test.Authorize(start, mailbox, "reconnect");

        // Act
        var location = await owner.CallbackAsync(callback);

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        Assert.Equal("/connections/accounts?accounts=reconnected", location);
        Assert.Equal(KeyValuePair.Create(target.Id, new StoredGrant(Saved, profile, tokens, test.SupportedAccess)), Assert.Single(grants.Accounts));
        Assert.Empty(otherGrants.Accounts);
        var session = await owner.ReadSessionAsync();
        Assert.Equal(owner.Session.SessionId, session.SessionId);
        Assert.Equal(ownerId, session.OwnerId);
    }

    [Theory]
    [InlineData("graph", "Mail.Read", "Mail.ReadWrite", "Calendars.Read", "Calendars.ReadWrite", "Tasks.Read", "Tasks.ReadWrite")]
    [InlineData("google", "https://www.googleapis.com/auth/gmail.readonly", "https://www.googleapis.com/auth/gmail.modify",
        "https://www.googleapis.com/auth/calendar.readonly", null,
        "https://www.googleapis.com/auth/tasks.readonly", "https://www.googleapis.com/auth/tasks")]
    public async Task RequestedScopesMatchTheProviderAndSelection(string provider, string mailRead, string mailWrite,
        string calendarRead, string? calendarWrite, string? tasksRead, string? tasksWrite)
    {
        var store = new OwnerStores();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider(), provider);
        using var owner = await test.SignInAsync(Guid.NewGuid());
        var signIn = provider == "graph" ? new[] { "openid", "profile", "email", "offline_access" } : ["openid", "profile", "email"];
        var path = $"/auth/accounts/{provider}/connect";
        string[] all = [.. signIn, mailRead, mailWrite, calendarRead, .. new[] { calendarWrite, tasksRead, tasksWrite }.OfType<string>()];
        await test.BeginAsync(owner, path, expectedScopes: all);
        await test.BeginAsync(owner, path, CalendarAccountAccess.Read, [.. signIn, calendarRead]);
        await test.BeginAsync(owner, path, MailAccountAccess.Write, [.. signIn, mailRead, mailWrite]);
        if (tasksRead is not null && tasksWrite is not null)
        {
            await test.BeginAsync(owner, path, TasksAccountAccess.Read, [.. signIn, tasksRead]);
            await test.BeginAsync(owner, path, TasksAccountAccess.Write | TasksAccountAccess.Read,
                [.. signIn, tasksRead, tasksWrite]);
        }

        using var none = await owner.PostAsync(path);
        Assert.Equal("/connections/accounts?accounts=select-access", none.Headers.Location?.OriginalString);
        if (provider == "google")
        {
            using var unsupported = await owner.PostAsync(path, access: CalendarAccountAccess.Write);
            Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        }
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
        var services = new ServiceCollection();
        services.AddOptions<ConnectedAccountScopeOptions>();
        services.Configure<ConnectedAccountScopeOptions>(options =>
        {
            options.RegisterAccessArea(TestAccountProviders.MailRead);
            options.Add(ConnectedAccountProviders.Graph, MailAccountAccess.ReadId, ["Mail.Read"], [typeof(IInboxChangesFeature)]);
        });
        var scopes = new ConnectedAccountScopes(services.BuildServiceProvider()
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<ConnectedAccountScopeOptions>>());
        var registration = new ConnectedAccountRegistration(new AccountProviderRegistration(TestAccountProviders.GraphKind,
            "client", "secret", "https://example.test/authorize", "https://example.test/token", "https://example.test/userinfo",
            ["openid"], new Dictionary<string, string>()), "https://accounts.example.test");

        Assert.Equal(["openid", "Mail.Read"], scopes.Requested(registration.Provider, MailAccountAccess.Read));
        Assert.Equal(MailAccountAccess.Read, scopes.Supported("graph"));
        using var omitted = System.Text.Json.JsonDocument.Parse("{}");
        Assert.Equal(MailAccountAccess.Read, scopes.Granted(omitted.RootElement, "graph", MailAccountAccess.Read));
    }

    [Fact]
    public void RegisteredAccessAreasAndProviderNormalizersApplyRegardlessOfRegistrationOrder()
    {
        // Arrange
        var extra = new ConnectedAccountAccess(SyntheticAccess);
        var builder = Host.CreateApplicationBuilder();
        builder.TayOs.AddAccountScopes("custom", SyntheticAccess, ["read"], includesWriteAccess: true, typeof(IInboxChangesFeature))
            .AddAccountScopes("other", SyntheticAccess, ["read"], typeof(IInboxChangesFeature))
            .AddAccountScopes("custom", UnregisteredAccess, ["read"], typeof(IMessageLinkFeature))
            .AddAccountAccessArea(new(SyntheticAccess, "Read contacts", "See saved contacts."))
            .AddAccountScopeNormalizer("custom", scope => scope == "urn:custom:read" ? "read" : scope);
        using var services = builder.Services.BuildServiceProvider();
        var scopes = new ConnectedAccountScopes(services.GetRequiredService<IOptions<ConnectedAccountScopeOptions>>());
        using var response = System.Text.Json.JsonDocument.Parse("""{"scope":"urn:custom:read"}""");

        // Act
        var grant = scopes.Granted(response.RootElement, "custom", extra | new ConnectedAccountAccess(UnregisteredAccess));

        // Assert
        Assert.Equal(extra, scopes.Supported("custom"));
        Assert.True(Assert.Single(scopes.Areas("custom")).IncludesWriteAccess);
        Assert.Equal(extra, grant);
        Assert.True(scopes.Allows("custom", grant, typeof(IInboxChangesFeature)));
        Assert.False(scopes.Allows("custom", new(UnregisteredAccess), typeof(IMessageLinkFeature)));
        Assert.Equal(ConnectedAccountAccess.None, scopes.Granted(response.RootElement, "other", extra));
        Assert.Equal(ConnectedAccountAccess.None, scopes.Granted(response.RootElement, "custom", MailAccountAccess.Read));
    }

    [Fact]
    public async Task OAuthAcceptsRegisteredAreaButRejectsUnknownAndCombinedFormValues()
    {
        // Arrange
        var extra = new ConnectedAccountAccess(SyntheticAccess);
        const string path = "/auth/accounts/google/connect";
        var store = new OwnerStores();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider(), configure: builder => builder
            .AddAccountAccessArea(new(SyntheticAccess, "Read contacts", "See saved contacts."))
            .AddAccountScopes("google", SyntheticAccess, ["test.contacts"], typeof(IInboxChangesFeature)));
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        var grants = new OAuthGrants(store[ownerId]);
        using var unknown = await owner.PostAsync(path, access: new(UnregisteredAccess));
        using var combined = await owner.SendAsync(HttpMethod.Post, path, new FormUrlEncodedContent(
            [new("__RequestVerificationToken", owner.Session.AntiforgeryToken), new("access", $"{SyntheticAccess},mail.read")]));

        var mailbox = test.Provider.Seed(ownerId, "provider-subject", "contact@example.test");
        var start = await test.BeginAsync(owner, path, extra, ["openid", "profile", "email", "test.contacts"]);
        var callback = test.Authorize(start, mailbox, "contacts", scope: "openid test.contacts https://www.googleapis.com/auth/gmail.readonly");

        // Act
        var location = await owner.CallbackAsync(callback);

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, combined.StatusCode);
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
        var store = new OwnerStores();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider());
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        var mailbox = test.Provider.Seed(ownerId, "synthetic-subject", "synthetic mailbox");
        var start = await test.BeginAsync(owner, "/auth/accounts/google/connect");

        Assert.Equal("/connections/accounts?accounts=no-access", await owner.CallbackAsync(test.Authorize(start, mailbox, "partial", scope: "openid email")));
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
        var store = new OwnerStores();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider());
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        var mailbox = test.Provider.Seed(ownerId, "synthetic-subject", "synthetic mailbox");
        test.Provider.SetFailure(mailbox, Enum.Parse<AccountProviderFailure>(failure));
        var target = new ReconnectTarget(Guid.NewGuid().ToString("N"), Guid.NewGuid());
        store[ownerId].GetReconnectTargetAsync(target.Id, Arg.Any<CancellationToken>()).Returns(target);
        var start = await test.BeginAsync(owner, $"/auth/accounts/google/reconnect/{target.Id}");

        Assert.Equal("/connections/accounts?accounts=failed", await owner.CallbackAsync(test.Authorize(start, mailbox, "failed-reconnect")));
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
