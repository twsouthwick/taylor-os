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
    private const ConnectedAccountAccess SyntheticAccess = (ConnectedAccountAccess)(1 << 28);
    private const ConnectedAccountAccess UnregisteredAccess = (ConnectedAccountAccess)(1 << 29);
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
    [InlineData("4", "8", "Mail.Read Mail.ReadWrite Calendars.Read Calendars.ReadWrite")]
    [InlineData("1", "0", "Mail.Read")]
    [InlineData("0", "2", "Calendars.Read")]
    [InlineData("0", "0", "")]
    public async Task ConnectRequestsExactlyTheScopesForTheNativeAreaChoices(string mail, string calendar, string expected)
    {
        await using var test = await ConnectedAccountTestHost.StartAsync(new OwnerStores(), new FakeTimeProvider(), "graph");
        using var owner = await test.SignInAsync(Guid.NewGuid());
        using var response = await owner.SendAsync(HttpMethod.Post, "/auth/accounts/graph/connect",
            new FormUrlEncodedContent([new("__RequestVerificationToken", owner.Session.AntiforgeryToken),
                new("mailAccess", mail), new("calendarAccess", calendar)]));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var destination = Assert.IsType<Uri>(response.Headers.Location);
        if (expected.Length == 0)
        {
            Assert.Equal("/settings/connections/accounts?accounts=select-access", destination.OriginalString);
        }
        else
        {
            Assert.Equal(test.Registration.Provider.AuthorizationEndpoint, destination.GetLeftPart(UriPartial.Path));
            var actual = QueryHelpers.ParseQuery(destination.Query)["scope"].ToString().Split(' ');
            Assert.Equal(test.Registration.Provider.SignInScopes.Concat(expected.Split(' ')).Order(), actual.Order());
        }
    }

    [Theory]
    [InlineData("mailAccess", "2")] // Calendar scope in the Mail field.
    [InlineData("calendarAccess", "8")] // Calendar write is unavailable for Google.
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
        var stores = new OwnerStores();
        var ownerId = Guid.NewGuid();
        await using var test = await ConnectedAccountTestHost.StartAsync(stores, new FakeTimeProvider(), "graph");
        using var owner = await test.SignInAsync(ownerId);
        using var response = await owner.SendAsync(HttpMethod.Post, "/auth/accounts/graph/connect",
            new FormUrlEncodedContent([new("__RequestVerificationToken", owner.Session.AntiforgeryToken),
                new("setup", "1"), new("intent", "calendar"), new("returnTo", "calendar"),
                new("mailAccess", "0"), new("calendarAccess", "2")]));
        var challenge = test.ReadChallenge(response, test.Registration.Provider.SignInScopes.Concat(["Calendars.Read"]));
        stores[ownerId].SaveGrantAsync(null, Arg.Any<ProviderAccount>(), Arg.Any<DelegatedTokens>(), default,
            ConnectedAccountAccess.CalendarRead).ReturnsForAnyArgs(new ConnectedAccountSave("connected", Saved));
        stores[ownerId].ClearReceivedCalls();

        var callback = outcome switch
        {
            "connected" => test.Authorize(challenge, test.Provider.Seed(ownerId, "synthetic", "Synthetic account"),
                "success", scope: "Calendars.Read Mail.ReadWrite"),
            "denied" => QueryHelpers.AddQueryString(challenge.Path, new Dictionary<string, string?>
                { ["state"] = challenge.State, ["error"] = "access_denied" }),
            _ => challenge.CallbackUrl("no-fake-code"),
        };
        var location = await owner.CallbackAsync(callback, includeCorrelation: correlation);
        Assert.Equal(correlation ? $"/settings/connections/accounts/add?accounts={outcome}&intent=calendar&returnTo=calendar" : "/settings/connections/accounts?accounts=failed",
            location);
        if (outcome == "connected")
        {
            await stores[ownerId].Received(1).SaveGrantAsync(null, Arg.Any<ProviderAccount>(), Arg.Any<DelegatedTokens>(),
                Arg.Any<CancellationToken>(), ConnectedAccountAccess.CalendarRead);
        }
        else
        {
            Assert.Empty(stores.ReceivedCalls());
            if (outcome == "denied")
                Assert.Equal(0, test.Provider.ExchangeAttempts);
        }
    }

    [Theory]
    [InlineData(null, false, "/settings/connections/accounts/add?accounts=connected")]
    [InlineData(null, true, "/settings/connections/accounts/fixture?accounts=connected")]
    [InlineData("", false, "/settings/connections/accounts/add?accounts=connected&returnTo=")]
    [InlineData("settings/connections/accounts", true, "/settings/connections/accounts/add?accounts=connected&returnTo=settings%2Fconnections%2Faccounts")]
    public async Task GenericSetupReturnsToTheNewAccountOnlyWhenStartedFromTheChooser(string? returnTo, bool chooser, string expected)
    {
        var stores = new OwnerStores();
        var ownerId = Guid.NewGuid();
        await using var test = await ConnectedAccountTestHost.StartAsync(stores, new FakeTimeProvider(), "graph");
        using var owner = await test.SignInAsync(ownerId);
        List<KeyValuePair<string, string>> fields =
            [new("__RequestVerificationToken", owner.Session.AntiforgeryToken), new("setup", "1"), new("mailAccess", "1")];
        if (returnTo is not null)
            fields.Add(new("returnTo", returnTo));
        if (chooser)
            fields.Add(new("fromChooser", "true"));
        using var response = await owner.SendAsync(HttpMethod.Post, "/auth/accounts/graph/connect", new FormUrlEncodedContent(fields));
        var challenge = test.ReadChallenge(response, test.Registration.Provider.SignInScopes.Concat(["Mail.Read"]));
        stores[ownerId].SaveGrantAsync(null, Arg.Any<ProviderAccount>(), Arg.Any<DelegatedTokens>(), default,
            ConnectedAccountAccess.MailRead).ReturnsForAnyArgs(new ConnectedAccountSave("connected", Saved) { Alias = "fixture" });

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
                new("mailAccess", "1"), new("calendarAccess", "2")]));
        var challenge = test.ReadChallenge(response, test.Registration.Provider.SignInScopes.Concat(["Mail.Read", "Calendars.Read"]));
        var callback = QueryHelpers.AddQueryString(challenge.Path, new Dictionary<string, string?>
            { ["state"] = challenge.State, ["error"] = "access_denied" });

        Assert.Equal($"/settings/connections/accounts/add?accounts=denied&intent=calendar&returnTo=calendar&account={alias}", await owner.CallbackAsync(callback));
        Assert.Equal(0, test.Provider.ExchangeAttempts);
    }

    [Theory]
    [InlineData("not-registered", "calendar")]
    [InlineData("calendar", "//outside.test")]
    [InlineData("calendar", "settings/connections/accounts/add")]
    [InlineData("calendar", "mail/analysis?returnTo=https://outside.test")]
    public async Task TamperedContextDoesNotStartProviderAuthorization(string intent, string returnTo)
    {
        var stores = new OwnerStores();
        await using var test = await ConnectedAccountTestHost.StartAsync(stores, new FakeTimeProvider(), "graph");
        using var owner = await test.SignInAsync(Guid.NewGuid());
        using var response = await owner.SendAsync(HttpMethod.Post, "/auth/accounts/graph/connect",
            new FormUrlEncodedContent([new("__RequestVerificationToken", owner.Session.AntiforgeryToken),
                new("setup", "1"), new("intent", intent), new("returnTo", returnTo), new("calendarAccess", "2")]));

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

        Assert.Equal("/settings/connections/accounts?accounts=failed", result);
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
    public async Task ReconnectPassesOnlyBoundIdentityRevisionAndGrantToStorage(string provider)
    {
        var store = new OwnerStores();
        var clock = new FakeTimeProvider();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, clock, provider);
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        using var other = await test.SignInAsync(Guid.NewGuid());
        var mailbox = test.Provider.Seed(ownerId, "provider-subject", "shared@example.test");
        var target = new ReconnectTarget(Guid.NewGuid().ToString("N"), Guid.NewGuid());
        var profile = new ProviderAccount("provider-subject", "shared@example.test");
        var tokens = new DelegatedTokens("synthetic-access-reconnect", "synthetic-refresh-reconnect",
            clock.GetUtcNow().AddHours(1), test.Registration.Provider.ClientId);
        store[ownerId].GetReconnectTargetAsync(target.Id, Arg.Any<CancellationToken>()).Returns(target);
        var access = test.SupportedAccess;
        store[ownerId].SaveGrantAsync(target, profile, tokens, Arg.Any<CancellationToken>(), access).Returns(new ConnectedAccountSave("reconnected", Saved));

        var path = $"/auth/accounts/{provider}/reconnect/{target.Id}";
        using var denied = await other.PostAsync(path, access: access);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        var start = await test.BeginAsync(owner, path);
        Assert.Equal("/settings/connections/accounts?accounts=reconnected", await owner.CallbackAsync(test.Authorize(start, mailbox, "reconnect")));

        await store[ownerId].Received(1).GetReconnectTargetAsync(target.Id, Arg.Any<CancellationToken>());
        await store[other.Session.OwnerId].Received(1).GetReconnectTargetAsync(target.Id, Arg.Any<CancellationToken>());
        await store[ownerId].Received(1).SaveGrantAsync(target, profile, tokens, Arg.Any<CancellationToken>(), access);
        Assert.Equal(3, store.ReceivedCalls().Count());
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
        await test.BeginAsync(owner, path, ConnectedAccountAccess.CalendarRead, [.. signIn, calendarRead]);
        await test.BeginAsync(owner, path, ConnectedAccountAccess.MailWrite, [.. signIn, mailRead, mailWrite]);
        if (tasksRead is not null && tasksWrite is not null)
        {
            await test.BeginAsync(owner, path, ConnectedAccountAccess.TasksRead, [.. signIn, tasksRead]);
            await test.BeginAsync(owner, path, ConnectedAccountAccess.TasksWrite | ConnectedAccountAccess.TasksRead,
                [.. signIn, tasksRead, tasksWrite]);
        }

        using var none = await owner.PostAsync(path);
        Assert.Equal("/settings/connections/accounts?accounts=select-access", none.Headers.Location?.OriginalString);
        if (provider == "google")
        {
            using var unsupported = await owner.PostAsync(path, access: ConnectedAccountAccess.CalendarWrite);
            Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        }
    }

    [Theory]
    [InlineData("0", "Mail.Read", ConnectedAccountAccess.MailRead)]
    [InlineData("16", "Mail.Read Tasks.Read", ConnectedAccountAccess.MailRead | ConnectedAccountAccess.TasksRead)]
    [InlineData("32", "Mail.Read Tasks.Read Tasks.ReadWrite",
        ConnectedAccountAccess.MailRead | ConnectedAccountAccess.TasksRead | ConnectedAccountAccess.TasksWrite)]
    public async Task ChangeAccessCanAddOrRemoveTasksWithoutChangingMail(string choice, string requested, ConnectedAccountAccess expected)
    {
        var store = new OwnerStores();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider(), "graph");
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        var target = new ReconnectTarget(Guid.NewGuid().ToString("N"), Guid.NewGuid());
        store[ownerId].GetReconnectTargetAsync(target.Id, Arg.Any<CancellationToken>()).Returns(target);
        store[ownerId].SaveGrantAsync(target, Arg.Any<ProviderAccount>(), Arg.Any<DelegatedTokens>(), Arg.Any<CancellationToken>(),
            expected).Returns(new ConnectedAccountSave("reconnected", Saved));

        var path = $"/auth/accounts/graph/reconnect/{target.Id}";
        using var response = await owner.SendAsync(HttpMethod.Post, path, new FormUrlEncodedContent(
            [new("__RequestVerificationToken", owner.Session.AntiforgeryToken), new("mailAccess", "1"), new("tasksAccess", choice)]));
        var start = test.ReadChallenge(response,
            [.. test.Registration.Provider.SignInScopes, .. requested.Split(' ')]);
        var profile = test.Provider.Seed(ownerId, "provider-subject", "synthetic");
        // Earlier provider consent may still appear in the token response after the owner turns Tasks off.
        var returned = choice == "16" ? "Mail.Read Tasks.Read" : "Mail.Read https://graph.microsoft.com/Tasks.ReadWrite";
        Assert.Equal("/settings/connections/accounts?accounts=reconnected", await owner.CallbackAsync(test.Authorize(start, profile, "tasks-access", scope: returned)));
        await store[ownerId].Received(1).SaveGrantAsync(target, Arg.Any<ProviderAccount>(), Arg.Any<DelegatedTokens>(),
            Arg.Any<CancellationToken>(), expected);
    }

    [Fact]
    public void ScopesComeOnlyFromRegisteredComponents()
    {
        var services = new ServiceCollection();
        services.AddOptions<ConnectedAccountScopeOptions>();
        services.Configure<ConnectedAccountScopeOptions>(options => options.Add(ConnectedAccountProviders.Graph,
            ConnectedAccountAccess.MailRead, ["Mail.Read"], [typeof(IInboxChangesFeature)]));
        var scopes = new ConnectedAccountScopes(services.BuildServiceProvider()
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<ConnectedAccountScopeOptions>>());
        var registration = new ConnectedAccountRegistration(new AccountProviderRegistration(TestAccountProviders.GraphKind,
            "client", "secret", "https://example.test/authorize", "https://example.test/token", "https://example.test/userinfo",
            ["openid"], new Dictionary<string, string>()), "https://accounts.example.test");

        Assert.Equal(["openid", "Mail.Read"], scopes.Requested(registration.Provider, ConnectedAccountAccess.MailRead));
        Assert.Equal(ConnectedAccountAccess.MailRead, scopes.Supported("graph"));
        using var omitted = System.Text.Json.JsonDocument.Parse("{}");
        Assert.Equal(ConnectedAccountAccess.MailRead, scopes.Granted(omitted.RootElement, "graph", ConnectedAccountAccess.MailRead));
    }

    [Fact]
    public void RegisteredAccessAreasAndProviderNormalizersApplyRegardlessOfRegistrationOrder()
    {
        const ConnectedAccountAccess extra = SyntheticAccess;
        var builder = Host.CreateApplicationBuilder();
        builder.TayOs.AddAccountScopes("custom", extra, ["read"], typeof(IInboxChangesFeature))
            .AddAccountScopes("other", extra, ["read"], typeof(IInboxChangesFeature))
            .AddAccountAccessArea(extra, "Read contacts")
            .AddAccountScopeNormalizer("custom", scope => scope == "urn:custom:read" ? "read" : scope);
        using var services = builder.Services.BuildServiceProvider();
        var options = services.GetRequiredService<IOptions<ConnectedAccountScopeOptions>>();
        var scopes = new ConnectedAccountScopes(options);
        using var response = System.Text.Json.JsonDocument.Parse("""{"scope":"urn:custom:read"}""");

        Assert.Equal(extra, scopes.Supported("custom"));
        Assert.Equal("Read contacts", scopes.AreaLabel(extra));
        Assert.Equal(extra, scopes.Granted(response.RootElement, "custom", extra));
        Assert.Equal(ConnectedAccountAccess.None, scopes.Granted(response.RootElement, "other", extra));
        Assert.Equal(ConnectedAccountAccess.None, scopes.Granted(response.RootElement, "custom", ConnectedAccountAccess.MailRead));
        Assert.Throws<ArgumentException>(() => options.Value.Add("custom", UnregisteredAccess, ["read"], [typeof(IInboxChangesFeature)]));
        Assert.Throws<ArgumentException>(() => options.Value.RegisterAccessArea(extra | ConnectedAccountAccess.MailRead, "Invalid"));
    }

    [Fact]
    public async Task OAuthAcceptsRegisteredAreaButRejectsUnknownAndCombinedFormValues()
    {
        const ConnectedAccountAccess extra = SyntheticAccess;
        const string path = "/auth/accounts/google/connect";
        var store = new OwnerStores();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider(), configure: builder => builder
            .AddAccountAccessArea(extra, "Read contacts")
            .AddAccountScopes("google", extra, ["test.contacts"], typeof(IInboxChangesFeature)));
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        using var unknown = await owner.PostAsync(path, access: UnregisteredAccess);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        using var combined = await owner.SendAsync(HttpMethod.Post, path, new FormUrlEncodedContent(
            [new("__RequestVerificationToken", owner.Session.AntiforgeryToken), new("access", $"{(int)(extra | ConnectedAccountAccess.MailRead)}")]));
        Assert.Equal(HttpStatusCode.BadRequest, combined.StatusCode);

        var mailbox = test.Provider.Seed(ownerId, "provider-subject", "contact@example.test");
        store[ownerId].SaveGrantAsync(null, Arg.Any<ProviderAccount>(), Arg.Any<DelegatedTokens>(), Arg.Any<CancellationToken>(),
            extra).Returns(new ConnectedAccountSave("connected", Saved));
        var start = await test.BeginAsync(owner, path, extra, ["openid", "profile", "email", "test.contacts"]);
        Assert.Equal("/settings/connections/accounts?accounts=connected", await owner.CallbackAsync(test.Authorize(start, mailbox, "contacts",
            scope: "openid test.contacts https://www.googleapis.com/auth/gmail.readonly")));
        await store[ownerId].Received(1).SaveGrantAsync(null, Arg.Any<ProviderAccount>(), Arg.Any<DelegatedTokens>(),
            Arg.Any<CancellationToken>(), extra);
    }

    [Fact]
    public async Task PartialConsentSavesOnlyWhatWasGrantedAndAWriteScopeAlsoGrantsRead()
    {
        var store = new OwnerStores();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider(), "graph");
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        var mailbox = test.Provider.Seed(ownerId, "provider-subject", "both@example.test");
        store[ownerId].SaveGrantAsync(null, Arg.Any<ProviderAccount>(), Arg.Any<DelegatedTokens>(), Arg.Any<CancellationToken>(),
            Arg.Any<ConnectedAccountAccess>()).Returns(new ConnectedAccountSave("connected", Saved));
        var start = await test.BeginAsync(owner, "/auth/accounts/graph/connect");
        Assert.Equal("/settings/connections/accounts?accounts=connected-partial-11", await owner.CallbackAsync(test.Authorize(start, mailbox, "partial",
            scope: "openid profile email Mail.Read https://graph.microsoft.com/Calendars.ReadWrite")));
        await store[ownerId].Received(1).SaveGrantAsync(null, Arg.Any<ProviderAccount>(), Arg.Any<DelegatedTokens>(),
            Arg.Any<CancellationToken>(), ConnectedAccountAccess.MailRead | ConnectedAccountAccess.CalendarRead | ConnectedAccountAccess.CalendarWrite);
    }

    [Fact]
    public async Task ChangeAccessDoesNotKeepPriorConsentOutsideTheSelection()
    {
        var store = new OwnerStores();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider());
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        var mailbox = test.Provider.Seed(ownerId, "provider-subject", "calendar@example.test");
        var target = new ReconnectTarget(Guid.NewGuid().ToString("N"), Guid.NewGuid());
        store[ownerId].GetReconnectTargetAsync(target.Id, Arg.Any<CancellationToken>()).Returns(target);
        store[ownerId].SaveGrantAsync(default, default!, default!, default, default).ReturnsForAnyArgs(new ConnectedAccountSave("reconnected", Saved));
        var reconnect = await test.BeginAsync(owner, $"/auth/accounts/google/reconnect/{target.Id}", ConnectedAccountAccess.CalendarRead);
        Assert.Equal("/settings/connections/accounts?accounts=reconnected", await owner.CallbackAsync(test.Authorize(reconnect, mailbox, "narrow",
            scope: "openid https://www.googleapis.com/auth/calendar.readonly https://www.googleapis.com/auth/gmail.modify")));
        await store[ownerId].Received(1).SaveGrantAsync(target, Arg.Any<ProviderAccount>(), Arg.Any<DelegatedTokens>(),
            Arg.Any<CancellationToken>(), ConnectedAccountAccess.CalendarRead);
    }

    [Theory]
    [InlineData("connect-mail")]
    [InlineData("reconnect-mail/{id}")]
    [InlineData("enable-cleanup/{id}")]
    public async Task RetiredPostsRequireAntiforgeryAndNeverStartOAuth(string route)
    {
        var store = new OwnerStores();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider());
        using var owner = await test.SignInAsync(Guid.NewGuid());
        var path = $"/auth/accounts/google/{route.Replace("{id}", Guid.NewGuid().ToString("N"))}";

        using var invalid = await owner.PostAsync(path, includeAntiforgery: false);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var retired = await owner.PostAsync(path);
        Assert.Equal("/settings/connections/accounts?accounts=option-moved", retired.Headers.Location?.OriginalString);
        Assert.False(retired.Headers.Contains("Set-Cookie"));
        Assert.Empty(store.ReceivedCalls());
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

        Assert.Equal("/settings/connections/accounts?accounts=no-access", await owner.CallbackAsync(test.Authorize(start, mailbox, "partial", scope: "openid email")));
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

        Assert.Equal("/settings/connections/accounts?accounts=failed", await owner.CallbackAsync(test.Authorize(start, mailbox, "failed-reconnect")));
        Assert.Equal(1, test.Provider.ExchangeAttempts);
        Assert.Single(store.ReceivedCalls()); // Only the reconnect lookup, never SaveAsync.
    }

    [Fact]
    public async Task RemoveChecksAntiforgeryAndUsesSignedInOwner()
    {
        var store = new OwnerStores();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider());
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        using var other = await test.SignInAsync(Guid.NewGuid());
        var id = Guid.NewGuid().ToString("N");
        store[ownerId].RemoveAsync(id, Arg.Any<CancellationToken>()).Returns(true);
        var path = $"/auth/accounts/remove/{id}";

        using var noAntiforgery = await owner.PostAsync(path, includeAntiforgery: false);
        Assert.Equal(HttpStatusCode.BadRequest, noAntiforgery.StatusCode);
        Assert.Empty(store.ReceivedCalls());
        using var notOwned = await other.PostAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, notOwned.StatusCode);
        using var removed = await owner.PostAsync(path);
        Assert.Equal("/settings/connections/accounts?accounts=removed-google", removed.Headers.Location?.OriginalString);
        await store[ownerId].Received(1).RemoveAsync(id, Arg.Any<CancellationToken>());
        await store[other.Session.OwnerId].Received(1).RemoveAsync(id, Arg.Any<CancellationToken>());
        Assert.Equal(0, test.Provider.ExchangeAttempts);
    }
}
