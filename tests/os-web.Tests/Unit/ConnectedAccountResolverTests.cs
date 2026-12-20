using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class ConnectedAccountResolverTests
{
    private const ConnectedAccountCapabilities Mail = ConnectedAccountCapabilities.Mail;
    private const ConnectedAccountCapabilities Calendar = ConnectedAccountCapabilities.Calendar;
    private static readonly Guid Owner = Guid.NewGuid();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-19T12:00:00Z"));
    private readonly OwnerStores _accounts = new();
    private readonly IMailboxCleanupWriter _writer = Substitute.For<IMailboxCleanupWriter>();
    private readonly OwnerChanges _changes;
    private readonly HashSet<string> _cleanupEnabled = new(StringComparer.Ordinal);

    public ConnectedAccountResolverTests() => _changes = new(_time, NullLogger<OwnerChanges>.Instance);

    public static TheoryData<string, int, bool, bool, bool, bool, bool> Bindings()
    {
        var data = new TheoryData<string, int, bool, bool, bool, bool, bool>();
        foreach (var provider in new[] { ConnectedAccountProviders.Graph, ConnectedAccountProviders.Google })
        {
            // Only Outlook supports calendar writes.
            var writes = provider == ConnectedAccountProviders.Graph;
            // provider, granted capabilities, CleanupEnabled => inbox, calendar read, calendar write, move
            data.Add(provider, (int)Mail, false, true, false, false, false);
            data.Add(provider, (int)Mail, true, true, false, false, true);
            data.Add(provider, (int)(Mail | Calendar), false, true, true, writes, false);
            data.Add(provider, (int)(Mail | Calendar), true, true, true, writes, true);
            data.Add(provider, (int)Calendar, true, false, true, writes, false);
            data.Add(provider, (int)ConnectedAccountCapabilities.None, true, false, false, false, false);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Bindings))]
    public async Task BindsOnlyTheFeaturesTheGrantAndSettingsAllow(string provider, int capabilities,
        bool cleanupEnabled, bool inbox, bool calendar, bool calendarWrite, bool move)
    {
        Seed(Owner, "alias-1", provider, (ConnectedAccountCapabilities)capabilities, cleanupEnabled);

        var account = Assert.IsAssignableFrom<IConnectedAccount>(await CreateResolver().GetAsync("alias-1", default));

        Assert.Equal("alias-1", account.Alias);
        Assert.Equal(provider, account.Provider.Id);
        Assert.Equal(provider == ConnectedAccountProviders.Graph ? "Outlook" : "Gmail", account.Provider.Label);
        Assert.Equal("synthetic@example.test", account.DisplayName);
        Assert.Equal(inbox, account.Features.Get<IInboxChangesFeature>() is not null);
        Assert.Equal(calendar, account.Features.Get<ICalendarReadFeature>() is not null);
        Assert.Equal(calendarWrite, account.Features.Get<ICalendarWriteFeature>() is not null);
        Assert.Equal(provider == ConnectedAccountProviders.Graph && !calendar,
            account.Features.Get<AccountFeatureGrantRequirements>()?.Features.Contains(typeof(ICalendarWriteFeature)) == true);
        Assert.Equal(move, account.Features.Get<IMailMoveFeature>() is not null);
        Assert.Equal(inbox, account.Features.Get<IConversationFeature>() is not null);
        Assert.Equal(inbox, account.Features.Get<IMessageLinkFeature>() is not null);
        if (inbox && provider == ConnectedAccountProviders.Google)
            Assert.Equal("https://mail.google.com/mail/#all/id%2F1", account.Features.GetRequiredFeature<IMessageLinkFeature>().WebLink("id/1"));
    }

    [Fact]
    public async Task AFeaturePolicyRemovesTheFeaturesItDeniesForTheAccount()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Graph, Mail | Calendar, cleanupEnabled: false);
        Seed(Owner, "alias-2", ConnectedAccountProviders.Graph, Mail | Calendar, cleanupEnabled: true);
        var policy = Substitute.For<IAccountFeaturePolicy>();
        policy.AllowsAsync(Arg.Any<AccountGrant>(), Arg.Any<Type>(), Arg.Any<CancellationToken>()).Returns(true);
        policy.AllowsAsync(Arg.Is<AccountGrant>(grant => grant.ConnectionId == "alias-1"), typeof(ICalendarWriteFeature),
            Arg.Any<CancellationToken>()).Returns(false);
        var resolver = CreateResolver(policy: policy);

        var denied = (await resolver.GetAsync("alias-1", default))!;
        Assert.Null(denied.Features.Get<ICalendarWriteFeature>());
        Assert.Throws<InvalidOperationException>(() => denied.Features.GetRequiredFeature<ICalendarWriteFeature>());
        Assert.True(denied.IsNotAllowed<ICalendarWriteFeature>());
        Assert.False(denied.Features.Get<AccountFeatureGrantRequirements>()?.Features.Contains(typeof(ICalendarWriteFeature)) == true);
        Assert.False(denied.IsNotAllowed<ICalendarReadFeature>());
        Assert.NotNull(denied.Features.Get<ICalendarReadFeature>());
        Assert.NotNull(denied.Features.Get<IInboxChangesFeature>());
        var allowed = (await resolver.GetAsync("alias-2", default))!;
        Assert.NotNull(allowed.Features.Get<ICalendarWriteFeature>());
        Assert.Null(allowed.Features.Get<AccountFeatureDenials>());
    }

    [Fact]
    public async Task TheAccountsChangeTokenFiresOnlyForItsOwnConnection()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Graph, Mail, cleanupEnabled: false);
        var account = (await CreateResolver().GetAsync("alias-1", default))!;

        _changes.Publish(Owner, ChangeTopic.Account("alias-2"));
        _changes.Publish(Guid.NewGuid(), ChangeTopic.Account("alias-1"));
        _changes.Publish(Owner, MailChangeTopics.Inbox("alias-1"));
        Assert.False(account.ChangeToken.HasChanged);

        // Reconnecting, disconnecting or changing the account's settings publishes its account topic.
        _changes.Publish(Owner, ChangeTopic.Account("alias-1"));
        Assert.True(account.ChangeToken.HasChanged);
        Assert.False((await CreateResolver().GetAsync("alias-1", default))!.ChangeToken.HasChanged);
    }

    [Fact]
    public async Task AChangeWhileTheGrantIsReadFiresTheBoundAccountsToken()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Graph, Mail, cleanupEnabled: false);
        _accounts[Owner].When(accounts => accounts.GetGrantAsync("alias-1", Arg.Any<CancellationToken>()))
            .Do(_ => _changes.Publish(Owner, ChangeTopic.Account("alias-1")));

        var account = (await CreateResolver().GetAsync("alias-1", default))!;

        Assert.True(account.ChangeToken.HasChanged);
    }

    [Fact]
    public async Task FeaturesWhoseComponentsArentRegisteredAreNotBound()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Graph, Mail | Calendar, cleanupEnabled: true);

        // Only Inbox sync registered its scopes, and no calendar reader or cleanup writer is available.
        var account = (await CreateResolver(registerCalendar: false, registerCleanup: false).GetAsync("alias-1", default))!;

        Assert.NotNull(account.Features.Get<IInboxChangesFeature>());
        Assert.Null(account.Features.Get<ICalendarReadFeature>());
        Assert.Null(account.Features.Get<ICalendarWriteFeature>());
        Assert.Null(account.Features.Get<IMailMoveFeature>());
    }

    [Fact]
    public async Task CalendarWritesNeedTheirScopeInTheCalendarGrant()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Graph, Mail | Calendar, cleanupEnabled: false);

        // Calendar sync is registered, but calendar changes and their write scope aren't.
        var account = (await CreateResolver(registerCalendarChanges: false).GetAsync("alias-1", default))!;

        Assert.NotNull(account.Calendar);
        Assert.Null(account.CalendarWrites);
    }

    [Fact]
    public async Task GoogleAccountsDontSupportCalendarWrites()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail | Calendar, cleanupEnabled: false);
        var account = (await CreateResolver().GetAsync("alias-1", default))!;

        Assert.Null(account.CalendarWrites);
        Assert.Equal("Google", account.Provider.CalendarLabel);
    }

    [Fact]
    public async Task FeaturesAreReadOnlyOnceBound()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail, cleanupEnabled: false);

        var account = (await CreateResolver().GetAsync("alias-1", default))!;

        Assert.True(account.Features.IsReadOnly);
        Assert.Throws<InvalidOperationException>(() => account.Features.Set(_writer));
        Assert.Throws<InvalidOperationException>(() => account.Features[typeof(IMailMoveFeature)] = null);
    }

    [Fact]
    public async Task AMissingFeatureIsNullAndARequiredOneThrows()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Graph, Mail, cleanupEnabled: false);
        var account = (await CreateResolver().GetAsync("alias-1", default))!;

        // Cleanup isn't enabled, so the provider's move feature isn't bound.
        Assert.Null(account.Cleanup);
        Assert.Null(account.Features.Get<IUnsupportedFeature>());
        Assert.Throws<InvalidOperationException>(() => account.Features.GetRequiredFeature<IMailMoveFeature>());
        Assert.NotNull(account.Features.GetRequiredFeature<IInboxChangesFeature>());
    }

    [Fact]
    public async Task AccountsAreScopedToTheirOwnerAndNeverShared()
    {
        var other = Guid.NewGuid();
        Seed(Owner, "alias-1", ConnectedAccountProviders.Graph, Mail, cleanupEnabled: true);
        var resolver = CreateResolver();

        var first = (ConnectedAccount)(await resolver.GetAsync("alias-1", default))!;
        var second = (ConnectedAccount)(await resolver.GetAsync("alias-1", default))!;

        // Another user's scope reads only that user's store.
        Assert.Null(await CreateResolver(owner: other).GetAsync("alias-1", default));
        Assert.NotSame(first, second);
        Assert.NotSame(first.Features.GetRequiredFeature<IMailMoveFeature>(), second.Features.GetRequiredFeature<IMailMoveFeature>());
        await _accounts[Owner].Received(2).GetGrantAsync("alias-1", Arg.Any<CancellationToken>());
        await _accounts[other].Received(1).GetGrantAsync("alias-1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnknownProvidersAndMismatchedAliasesResolveToNothing()
    {
        Seed(Owner, "alias-1", "unknown", Mail, cleanupEnabled: false);
        _accounts[Owner].GetGrantAsync("alias-2", Arg.Any<CancellationToken>()).Returns(Grant("other-alias", ConnectedAccountProviders.Graph, Mail));
        var resolver = CreateResolver();

        Assert.Null(await resolver.GetAsync("alias-1", default));
        Assert.Null(await resolver.GetAsync("alias-2", default));
        Assert.Equal((null, true), await resolver.ResolveAsync("alias-1", default));
        Assert.Equal((null, false), await resolver.ResolveAsync("alias-2", default));
        Assert.Equal((null, false), await resolver.ResolveAsync("missing", default));
    }

    [Fact]
    public async Task MovesUseTheAccountsTokenAndRecheckAuthorizationBeforeSending()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail, cleanupEnabled: true);
        _writer.MoveAsync(default!, default!, default!, default!, default).ReturnsForAnyArgs(CleanupWriteResult.Moved);
        var move = (await CreateResolver().GetAsync("alias-1", default))!.Features.GetRequiredFeature<IMailMoveFeature>();
        List<bool> checks = [];

        Assert.Equal(CleanupWriteResult.Moved, await move.MoveAsync("message-1", GmailCleanupDestination.Archive,
            (retry, _) => { checks.Add(retry); return Task.FromResult(true); }, default));
        Assert.Null(await move.MoveAsync("message-2", GmailCleanupDestination.Archive, (_, _) => Task.FromResult(false), default));

        Assert.Equal([false], checks);
        await _writer.Received(1).MoveAsync(Arg.Any<HttpClient>(), "synthetic-access",
            "message-1", GmailCleanupDestination.Archive, Arg.Any<CancellationToken>());
        await _writer.DidNotReceive().MoveAsync(Arg.Any<HttpClient>(), Arg.Any<string>(),
            "message-2", Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ARejectedMoveIsSentOnceMoreWithARefreshedTokenOnlyIfStillAuthorized(bool stillAuthorized, bool resent)
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail, cleanupEnabled: true);
        _writer.MoveAsync(Arg.Any<HttpClient>(), "synthetic-access", Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>()).Returns(CleanupWriteResult.ReconnectRequired);
        _writer.MoveAsync(Arg.Any<HttpClient>(), "synthetic-refreshed", Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>()).Returns(CleanupWriteResult.Moved);
        var move = (await CreateResolver(refresher: Refresher()).GetAsync("alias-1", default))!.Features.GetRequiredFeature<IMailMoveFeature>();
        List<bool> checks = [];

        var result = await move.MoveAsync("message-1", GmailCleanupDestination.Archive,
            (retry, _) => { checks.Add(retry); return Task.FromResult(!retry || stillAuthorized); }, default);

        Assert.Equal(resent ? CleanupWriteResult.Moved : null, result);
        Assert.Equal([false, true], checks);
        await _writer.Received(resent ? 1 : 0).MoveAsync(Arg.Any<HttpClient>(), "synthetic-refreshed",
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnUnconfirmedMoveIsNeverRetried()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail, cleanupEnabled: true);
        _writer.MoveAsync(default!, default!, default!, default!, default).ReturnsForAnyArgs(CleanupWriteResult.Unknown);
        var refresher = Refresher();
        var move = (await CreateResolver(refresher: refresher).GetAsync("alias-1", default))!.Features.GetRequiredFeature<IMailMoveFeature>();

        Assert.Equal(CleanupWriteResult.Unknown,
            await move.MoveAsync("message-1", GmailCleanupDestination.Archive, (_, _) => Task.FromResult(true), default));

        await _writer.ReceivedWithAnyArgs(1).MoveAsync(default!, default!, default!, default!, default);
        await refresher.DidNotReceiveWithAnyArgs().RefreshAsync(default!, default!, default!, default, default);
    }

    [Fact]
    public async Task ARejectedConversationReadIsReauthorizedAndRetriedOnceWithARefreshedToken()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail, cleanupEnabled: false);
        List<string?> tokens = [];
        var mail = new StubTransport(request =>
        {
            var token = request.Headers.Authorization?.Parameter;
            tokens.Add(token);
            return token == "synthetic-access"
                ? new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized)
                : new HttpResponseMessage
                {
                    Content = new StringContent("""
                        {"id":"thread-1","messages":[{"id":"message-1","threadId":"thread-1","internalDate":"0",
                          "payload":{"mimeType":"text/plain","body":{"size":2,"data":"aGk"}}}]}
                        """, System.Text.Encoding.UTF8, "application/json")
                };
        });
        var conversations = (await CreateResolver(refresher: Refresher(), mail: mail).GetAsync("alias-1", default))!
            .Features.GetRequiredFeature<IConversationFeature>();
        var checks = 0;

        var messages = await conversations.ReadAsync(new TriageThread("t:thread-1", "thread-1", [new("message-1", 0, null)]),
            _ => { checks++; return Task.CompletedTask; }, default);

        Assert.Equal("hi", Assert.Single(messages).Body);
        Assert.Equal(["synthetic-access", "synthetic-refreshed"], tokens);
        // Around each token, and once more before the rejected token is renewed.
        Assert.Equal(5, checks);
    }

    [Fact]
    public async Task ARejectedReadIsRetriedOnceWithARefreshedToken()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Calendar, cleanupEnabled: false);
        List<string?> tokens = [];
        // Google rejects the stored token; the refreshed one reads an empty calendar list.
        using var google = new HttpClient(new StubTransport(request =>
        {
            var token = request.Headers.Authorization?.Parameter;
            tokens.Add(token);
            return token == "synthetic-access"
                ? new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized)
                : new HttpResponseMessage { Content = new StringContent("""{"items":[]}""", System.Text.Encoding.UTF8, "application/json") };
        }));
        var account = (await CreateResolver(refresher: Refresher(), googleCalendar: google).GetAsync("alias-1", default))!;

        Assert.Empty(await account.Features.GetRequiredFeature<ICalendarReadFeature>().ReadCalendarsAsync(_time.GetUtcNow(), _time.GetUtcNow().AddDays(1), default));

        Assert.Equal(["synthetic-access", "synthetic-refreshed"], tokens);
    }

    [Fact]
    public async Task AnUnreadableTokenResponseIsReportedAsUnreadableCalendarData()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Calendar, cleanupEnabled: false);
        var refresher = Substitute.For<IDelegatedTokenRefresher>();
        refresher.RefreshAsync(default!, default!, default!, default, default).ReturnsForAnyArgs(
            Task.FromException<DelegatedTokens>(new AccountProviderException(AccountProviderFailure.ReconnectRequired)
            {
                InvalidTokenResponsePath = "$.expires_in"
            }));
        _time.Advance(TimeSpan.FromMinutes(59));
        var calendar = (await CreateResolver(refresher: refresher).GetAsync("alias-1", default))!.Features.GetRequiredFeature<ICalendarReadFeature>();

        var error = await Assert.ThrowsAsync<CalendarPayloadException>(() =>
            calendar.ReadCalendarsAsync(_time.GetUtcNow(), _time.GetUtcNow().AddDays(1), default));

        Assert.Equal(("token", "$.expires_in"), (error.Stage, error.JsonPath));
    }

    private IDelegatedTokenRefresher Refresher()
    {
        var refresher = Substitute.For<IDelegatedTokenRefresher>();
        refresher.RefreshAsync(default!, default!, default!, default, default).ReturnsForAnyArgs(call =>
            call.Arg<DelegatedTokens>() with { AccessToken = "synthetic-refreshed", ExpiresAtUtc = _time.GetUtcNow().AddHours(1) });
        return refresher;
    }

    private void Seed(Guid owner, string alias, string provider, ConnectedAccountCapabilities capabilities, bool cleanupEnabled)
    {
        _accounts[owner].GetGrantAsync(alias, Arg.Any<CancellationToken>()).Returns(Grant(alias, provider, capabilities));
        if (cleanupEnabled)
        {
            _cleanupEnabled.Add(alias);
        }
    }

    private AccountGrant Grant(string alias, string provider, ConnectedAccountCapabilities capabilities) =>
        new(alias, provider, "synthetic-subject", Guid.NewGuid(),
            new DelegatedTokens("synthetic-access", "synthetic-refresh", _time.GetUtcNow().AddHours(1), "synthetic-client.apps.googleusercontent.com"), [],
            capabilities, "synthetic@example.test");

    // Stands in for the mail module's policy, which allows cleanup moves only on accounts with cleanup turned on.
    private sealed class CleanupSettingPolicy(HashSet<string> enabled) : IAccountFeaturePolicy
    {
        public ValueTask<bool> AllowsAsync(AccountGrant grant, Type feature, CancellationToken ct) =>
            ValueTask.FromResult(feature != typeof(IMailMoveFeature) || enabled.Contains(grant.ConnectionId));
    }

    private ConnectedAccountResolver CreateResolver(bool registerCalendar = true, bool registerCleanup = true,
        IDelegatedTokenRefresher? refresher = null, HttpClient? googleCalendar = null, bool registerCalendarChanges = true,
        HttpMessageHandler? mail = null, Guid? owner = null, IAccountFeaturePolicy? policy = null)
    {
        var user = owner ?? Owner;
        var settings = TestAccountProviders.Settings(key => key switch
        {
            "GOOGLE_CLIENT_ID" => "synthetic-client.apps.googleusercontent.com",
            "GOOGLE_CLIENT_SECRET" => "synthetic-secret",
            "TAYOS_CONNECTED_ACCOUNTS_ORIGIN" => "https://tayos.example.test",
            _ => null
        });
        var services = new ServiceCollection().AddSingleton<TimeProvider>(_time).AddOptions();
        services.AddTestMicrosoft();
        services.AddTestGoogle();
        services.RemoveAllKeyed<IMailboxCleanupWriter>(ConnectedAccountProviders.Graph);
        services.RemoveAllKeyed<IMailboxCleanupWriter>(ConnectedAccountProviders.Google);
        services.AddSingleton<IHtmlToText>(MailHtmlToText.Instance);
        // Leave out the scopes of the components a test doesn't register, so the features that need them aren't bound.
        services.AddSingleton(provider =>
        {
            var registered = provider.GetRequiredService<IOptions<ConnectedAccountScopeOptions>>().Value;
            var options = new ConnectedAccountScopeOptions();
            foreach (var request in registered.Requests.Where(request => request.Provider != ConnectedAccountProviders.Graph
                || ((registerCalendar || request.Capability != Calendar)
                    && (registerCalendarChanges || request.Feature != typeof(ICalendarWriteFeature))
                    && (registerCleanup || request.Use != ConnectedAccountScopeUse.Cleanup))))
            {
                options.Add(request.Provider, request.Capability, request.Use, request.Feature, request.Scopes);
            }
            return new ConnectedAccountScopes(Options.Create(options));
        });
        if (registerCleanup)
        {
            services.AddKeyedSingleton(ConnectedAccountProviders.Graph, _writer);
            services.AddKeyedSingleton(ConnectedAccountProviders.Google, _writer);
        }
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => mail is null ? new HttpClient() : new HttpClient(mail, disposeHandler: false));
        if (registerCalendar)
        {
            http.CreateClient(TestAccountProviders.GoogleCalendarClient).Returns(_ => googleCalendar ?? new HttpClient());
            services.AddSingleton(http);
        }
        services.AddSingleton<IAccountFeaturePolicy>(new CleanupSettingPolicy(_cleanupEnabled));
        if (policy is not null)
        {
            services.AddSingleton(policy);
        }
        var provider = services.BuildServiceProvider();
        return new ConnectedAccountResolver(_accounts[user], settings,
            provider.GetRequiredService<ConnectedAccountScopes>(), refresher ?? new DelegatedTokenRefresher(), http, provider, _time,
            new CurrentUserChanges(_changes, TestUsers.User(user)), NullLogger<ConnectedAccountResolver>.Instance);
    }

    internal interface IUnsupportedFeature;

    private sealed class StubTransport(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
