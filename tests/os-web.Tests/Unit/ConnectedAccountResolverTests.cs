using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class ConnectedAccountResolverTests
{
    private static readonly ConnectedAccountAccess Mail = MailAccountAccess.Read;
    private static readonly ConnectedAccountAccess Calendar = CalendarAccountAccess.Read;
    private static readonly ConnectedAccountAccess All = new(TestAccountProviders.Areas.Select(area => area.Id));
    private static readonly Guid Owner = Guid.NewGuid();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-19T12:00:00Z"));
    private readonly OwnerStores _accounts = new();
    private readonly IMailboxCleanupWriter _writer = Substitute.For<IMailboxCleanupWriter>();
    private readonly OwnerChanges _changes;

    public ConnectedAccountResolverTests() => _changes = new(_time, NullLogger<OwnerChanges>.Instance);

    public static TheoryData<string, ConnectedAccountAccess, bool, bool, bool, bool> Bindings()
    {
        var data = new TheoryData<string, ConnectedAccountAccess, bool, bool, bool, bool>();
        foreach (var provider in new[] { ConnectedAccountProviders.Graph, ConnectedAccountProviders.Google })
        {
            // Only Outlook supports calendar writes.
            var writes = provider == ConnectedAccountProviders.Graph;
            data.Add(provider, Mail, true, false, false, false);
            data.Add(provider, Mail | MailAccountAccess.Write, true, false, false, true);
            data.Add(provider, Mail | Calendar, true, true, false, false);
            data.Add(provider, All, true, true, writes, true);
            data.Add(provider, Calendar, false, true, false, false);
            data.Add(provider, ConnectedAccountAccess.None, false, false, false, false);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Bindings))]
    public async Task BindsOnlyTheFeaturesTheStoredAccessAllows(string provider, ConnectedAccountAccess access,
        bool inbox, bool calendar, bool calendarWrite, bool move)
    {
        Seed(Owner, "alias-1", provider, access);

        var account = Assert.IsAssignableFrom<IConnectedAccount>(await CreateResolver().GetAsync("alias-1", default));

        Assert.Equal("alias-1", account.Alias);
        Assert.Equal(provider, account.Provider.Id);
        Assert.Equal(provider == ConnectedAccountProviders.Graph ? "Outlook" : "Gmail", account.Provider.Label);
        Assert.Equal("synthetic@example.test", account.DisplayName);
        Assert.Equal(inbox, account.Features.Get<IInboxChangesFeature>() is not null);
        Assert.Equal(calendar, account.Features.Get<ICalendarReadFeature>() is not null);
        Assert.Equal(calendarWrite, account.Features.Get<ICalendarWriteFeature>() is not null);
        Assert.Equal(provider == ConnectedAccountProviders.Graph && !calendarWrite,
            account.Features.Get<AccountFeatureGrantRequirements>()?.Features.Contains(typeof(ICalendarWriteFeature)) == true);
        Assert.Equal(move, account.Features.Get<IMailMoveFeature>() is not null);
        Assert.Equal(inbox, account.Features.Get<IConversationFeature>() is not null);
        Assert.Equal(inbox, account.Features.Get<IMessageLinkFeature>() is not null);
        if (inbox && provider == ConnectedAccountProviders.Google)
            Assert.Equal("https://mail.google.com/mail/#all/id%2F1", account.Features.GetRequiredFeature<IMessageLinkFeature>().WebLink("id/1"));
    }

    [Fact]
    public async Task AStoredAreaMustBeRegisteredEvenWhenAProviderMapsItToAFeature()
    {
        // Arrange
        const string known = "home.read";
        const string unknown = "retired.read";
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, new(known, unknown));
        var resolver = CreateResolver(configure: builder => builder
            .AddAccountAccessArea(new(known, "Home", "Read home status."))
            .AddAccountScopes(ConnectedAccountProviders.Google, known, ["home"], typeof(RegisteredAreaFeature))
            .AddAccountScopes(ConnectedAccountProviders.Google, unknown, ["retired"], typeof(UnregisteredAreaFeature))
            .AddFeatureProvider<IAccountFeatureContext, AddAreaFeatures>());

        // Act
        var account = await resolver.GetAsync("alias-1", default);

        // Assert
        Assert.NotNull(account);
        Assert.Equal(new ConnectedAccountAccess(known), account.Access);
        Assert.NotNull(account.Features.Get<RegisteredAreaFeature>());
        Assert.Null(account.Features.Get<UnregisteredAreaFeature>());
    }

    [Fact]
    public async Task ADenialLinkRemovesTheFeatureAndRecordsTheDenial()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Graph, Mail | Calendar | CalendarAccountAccess.Write);
        Seed(Owner, "alias-2", ConnectedAccountProviders.Graph, All);
        var resolver = CreateResolver(configure: tayOs => tayOs.AddFeatureProvider<IAccountFeatureContext, DenyFirstCalendarWrites>(order: 10));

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
    public async Task AProvidersDataUsePolicyIsBoundOnItsAccountsAfterEveryProviderLink()
    {
        // Arrange
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail);
        Seed(Owner, "alias-2", ConnectedAccountProviders.Graph, Mail);
        var policy = new AccountDataUse(ModelUse.Never, TimeSpan.FromHours(1));
        var resolver = CreateResolver(configure: tayOs => tayOs
            .AddAccountDataUse(ConnectedAccountProviders.Google, policy)
            .AddFeatureProvider<IAccountFeatureContext, LoosenDataUse>(order: int.MaxValue));

        // Act
        var restricted = (await resolver.GetAsync("alias-1", default))!;
        var other = (await resolver.GetAsync("alias-2", default))!;

        // Assert
        Assert.Equal(policy, restricted.DataUse);
        Assert.Null(other.Features.Get<AccountDataUse>());
        Assert.Equal(AccountDataUse.Unrestricted, other.DataUse);
    }

    [Fact]
    public async Task ADecoratorLinkWrapsTheProvidersCalendarReads()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail | Calendar);
        var resolver = CreateResolver(configure: tayOs => tayOs.AddFeatureProvider<IAccountFeatureContext, WrapCalendarReads>(order: 10));

        var account = (await resolver.GetAsync("alias-1", default))!;

        var wrapped = Assert.IsType<WrappedCalendar>(account.Calendar);
        Assert.Equal("GoogleCalendarReadFeature", wrapped.Inner.GetType().Name);
    }

    [Fact]
    public async Task TheScopeFilterRunsLastAndKeepsMarkersAndUncoveredFeatures()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail);
        var resolver = CreateResolver(configure: tayOs => tayOs.AddFeatureProvider<IAccountFeatureContext, AddUngrantedFeatures>(order: int.MinValue));

        var account = (await resolver.GetAsync("alias-1", default))!;

        // The calendar scopes weren't granted, so a later link's calendar features are removed; the rest stay.
        Assert.Null(account.Calendar);
        Assert.Null(account.CalendarWrites);
        Assert.NotNull(account.Features.Get<UncoveredFeature>());
        Assert.True(account.IsNotAllowed<IMailMoveFeature>());
        Assert.NotNull(account.Inbox);
    }

    [Fact]
    public void ProviderRowMatchesOnlyTheRowsExactType()
    {
        var row = new OtherProviderRow { ProviderAccountId = "synthetic-subject" };
        var context = new AccountFeatureContext(Substitute.For<IConnectedAccount>(),
            Grant("alias-1", ConnectedAccountProviders.Graph, Mail) with { ProviderRow = row }, Substitute.For<IAccessTokenSource>(),
            new HttpClient(), new ConnectedAccountScopes(Options.Create(new ConnectedAccountScopeOptions())),
            new ServiceCollection().BuildServiceProvider(), isCurrentClient: true);

        Assert.Same(row, context.ProviderRow<OtherProviderRow>());
        Assert.Null(context.ProviderRow<ProviderAccountRow>());
        Assert.Null(context.ProviderRow<object>());
    }

    [Fact]
    public async Task ProviderLinksStandAsideForOtherProvidersRows()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Graph, Mail);
        _accounts[Owner].GetGrantAsync("alias-1", Arg.Any<CancellationToken>())
            .Returns(Grant("alias-1", ConnectedAccountProviders.Graph, Mail) with
            {
                ProviderRow = new OtherProviderRow { ProviderAccountId = "synthetic-subject" }
            });

        var account = (await CreateResolver().GetAsync("alias-1", default))!;

        // Neither provider binds an account whose row isn't its own.
        Assert.Null(account.Inbox);
        Assert.Null(account.Conversations);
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
        Seed(Owner, "alias-1", ConnectedAccountProviders.Graph, All);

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
    public async Task EachOwnerBindsOnlyTheirOwnGrantForASharedAlias()
    {
        // Arrange
        var other = Guid.NewGuid();
        const string alias = "alias-1";
        var mail = Grant(alias, ConnectedAccountProviders.Graph, Mail);
        var calendar = Grant(alias, ConnectedAccountProviders.Graph, Calendar);
        _accounts[Owner].GetGrantAsync(alias, Arg.Any<CancellationToken>()).Returns(mail);
        _accounts[other].GetGrantAsync(alias, Arg.Any<CancellationToken>()).Returns(calendar);
        var mailUser = CreateResolver().User;
        var calendarUser = CreateResolver(owner: other).User;

        // Act
        var results = await Task.WhenAll(mailUser.BindAccountAsync(alias, mail.Revision, default),
            calendarUser.BindAccountAsync(alias, calendar.Revision, default));

        // Assert
        Assert.Equal(AccountGrantBindingStatus.Bound, results[0].Status);
        Assert.Equal(Mail, results[0].Account?.Access);
        Assert.Equal(AccountGrantBindingStatus.Bound, results[1].Status);
        Assert.Equal(Calendar, results[1].Account?.Access);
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

    [Theory]
    [InlineData(false, AccountGrantBindingStatus.RevisionChanged)]
    [InlineData(true, AccountGrantBindingStatus.Bound)]
    public async Task BindingExposesFeaturesOnlyForTheCurrentGrantRevision(bool current, AccountGrantBindingStatus expected)
    {
        // Arrange
        var grant = Grant("alias-1", ConnectedAccountProviders.Graph, Mail);
        _accounts[Owner].GetGrantAsync(grant.ConnectionId, Arg.Any<CancellationToken>()).Returns(grant);
        var user = CreateResolver().User;
        var revision = current ? grant.Revision : Guid.NewGuid();

        // Act
        var (bound, status) = await user.BindAccountAsync(grant.ConnectionId, revision, default);

        // Assert
        Assert.Equal(expected, status);
        if (current)
        {
            Assert.NotNull(bound?.Inbox);
            Assert.Equal(Mail, bound.Access);
        }
        else
        {
            Assert.Null(bound);
        }
    }

    [Fact]
    public async Task MovesUseTheAccountsTokenAndRecheckAuthorizationBeforeSending()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail, cleanupEnabled: true);
        _writer.MoveAsync(default!, default!, default!, default, default!, default!, default).ReturnsForAnyArgs(CleanupWriteResult.Moved);
        var move = (await CreateResolver().GetAsync("alias-1", default))!.Features.GetRequiredFeature<IMailMoveFeature>();
        List<bool> checks = [];

        Assert.Equal(CleanupWriteResult.Moved, await move.MoveAsync("message-1", GmailCleanupDestination.Archive,
            (retry, _) => { checks.Add(retry); return Task.FromResult(true); }, default));
        Assert.Null(await move.MoveAsync("message-2", GmailCleanupDestination.Archive, (_, _) => Task.FromResult(false), default));

        Assert.Equal([false], checks);
        await _writer.Received(1).MoveAsync(Arg.Any<HttpClient>(), "synthetic-access",
            "message-1", null, GmailCleanupDestination.Archive, Arg.Any<Func<CancellationToken, Task<bool>>>(), Arg.Any<CancellationToken>());
        await _writer.DidNotReceive().MoveAsync(Arg.Any<HttpClient>(), Arg.Any<string>(),
            "message-2", Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<Func<CancellationToken, Task<bool>>>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ARejectedMoveIsSentOnceMoreWithARefreshedTokenOnlyIfStillAuthorized(bool stillAuthorized, bool resent)
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail, cleanupEnabled: true);
        _writer.MoveAsync(Arg.Any<HttpClient>(), "synthetic-access", Arg.Any<string>(), "Label_1", Arg.Any<string>(),
            Arg.Any<Func<CancellationToken, Task<bool>>>(), Arg.Any<CancellationToken>()).Returns(CleanupWriteResult.ReconnectRequired);
        _writer.MoveAsync(Arg.Any<HttpClient>(), "synthetic-refreshed", Arg.Any<string>(), "Label_1", Arg.Any<string>(),
            Arg.Any<Func<CancellationToken, Task<bool>>>(), Arg.Any<CancellationToken>()).Returns(CleanupWriteResult.Moved);
        var move = (await CreateResolver(refresher: Refresher()).GetAsync("alias-1", default))!.Features.GetRequiredFeature<IMailMoveFeature>();
        List<bool> checks = [];

        var result = await move.MoveAsync("message-1", "Label_1", GmailCleanupDestination.Archive,
            (retry, _) => { checks.Add(retry); return Task.FromResult(!retry || stillAuthorized); }, default);

        Assert.Equal(resent ? CleanupWriteResult.Moved : null, result);
        Assert.Equal([false, true], checks);
        await _writer.Received(resent ? 1 : 0).MoveAsync(Arg.Any<HttpClient>(), "synthetic-refreshed",
            Arg.Any<string>(), "Label_1", Arg.Any<string>(), Arg.Any<Func<CancellationToken, Task<bool>>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnUnconfirmedMoveIsNeverRetried()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail, cleanupEnabled: true);
        _writer.MoveAsync(default!, default!, default!, default, default!, default!, default).ReturnsForAnyArgs(CleanupWriteResult.Unknown);
        var refresher = Refresher();
        var move = (await CreateResolver(refresher: refresher).GetAsync("alias-1", default))!.Features.GetRequiredFeature<IMailMoveFeature>();

        Assert.Equal(CleanupWriteResult.Unknown,
            await move.MoveAsync("message-1", GmailCleanupDestination.Archive, (_, _) => Task.FromResult(true), default));

        await _writer.ReceivedWithAnyArgs(1).MoveAsync(default!, default!, default!, default, default!, default!, default);
        await refresher.DidNotReceiveWithAnyArgs().RefreshAsync(default!, default!, default!, default, default);
    }

    [Fact]
    public async Task APreviouslyBoundMailFeatureCannotSendForARemovedAccount()
    {
        var provider = ConnectedAccountProviders.Google;
        const string alias = "alias-1";
        Seed(Owner, alias, provider, Mail, cleanupEnabled: true);
        var resolver = CreateResolver();
        var account = Assert.IsAssignableFrom<IConnectedAccount>(await resolver.GetAsync(alias, default));
        var move = account.Features.GetRequiredFeature<IMailMoveFeature>();

        var store = _accounts[Owner];
        store.GetGrantAsync(alias, Arg.Any<CancellationToken>()).Returns((AccountGrant?)null);
        store.GetReconnectTargetAsync(alias, Arg.Any<CancellationToken>()).Returns((ReconnectTarget?)null);
        Assert.Null(await resolver.GetAsync(alias, default));
        var failure = await Assert.ThrowsAsync<AccountProviderException>(() => move.MoveAsync("message-1", GmailCleanupDestination.Archive,
            (_, _) => Task.FromResult(true), default));
        Assert.Equal(AccountProviderFailure.NotFound, failure.Failure);
        await _writer.DidNotReceiveWithAnyArgs().MoveAsync(default!, default!, default!, default, default!, default!, default);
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

    private void Seed(Guid owner, string alias, string provider, ConnectedAccountAccess access, bool cleanupEnabled = false)
    {
        var grant = Grant(alias, provider, access | (cleanupEnabled ? MailAccountAccess.Write : default));
        var store = _accounts[owner];
        var refresh = Substitute.For<IAccountTokenRefreshScope>();
        refresh.ReadGrantAsync(Arg.Any<CancellationToken>()).Returns(call => store.GetGrantAsync(alias, call.Arg<CancellationToken>()));
        refresh.SaveAsync(Arg.Any<AccountGrant>(), Arg.Any<DelegatedTokens>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<AccountGrant>() with { Tokens = call.Arg<DelegatedTokens>() });
        store.OpenTokenRefreshAsync(alias, Arg.Any<CancellationToken>()).Returns(refresh);
        store.GetGrantAsync(alias, Arg.Any<CancellationToken>()).Returns(grant);
        store.GetReconnectTargetAsync(alias, Arg.Any<CancellationToken>()).Returns(new ReconnectTarget(alias, grant.Revision));
    }

    private AccountGrant Grant(string alias, string provider, ConnectedAccountAccess capabilities) =>
        new(alias, provider, "synthetic-subject", Guid.NewGuid(),
            new DelegatedTokens("synthetic-access", "synthetic-refresh", _time.GetUtcNow().AddHours(1), "synthetic-client.apps.googleusercontent.com"), [],
            capabilities, "synthetic@example.test") { ProviderRow = TestAccountProviders.Row(provider, "synthetic-subject") };

    private TestResolver CreateResolver(bool registerCalendar = true, bool registerCleanup = true,
        IDelegatedTokenRefresher? refresher = null, HttpClient? googleCalendar = null, bool registerCalendarChanges = true,
        HttpMessageHandler? mail = null, Guid? owner = null, Action<ITayOsBuilder>? configure = null)
    {
        var user = owner ?? Owner;
        var settings = TestAccountProviders.Settings(key => key switch
        {
            "GOOGLE_CLIENT_ID" => "synthetic-client.apps.googleusercontent.com",
            "GOOGLE_CLIENT_SECRET" => "synthetic-secret",
            "TAYOS_CONNECTED_ACCOUNTS_ORIGIN" => "https://tayos.example.test",
            _ => null
        });
        var builder = Host.CreateEmptyApplicationBuilder(null);
        var services = builder.Services.AddSingleton<TimeProvider>(_time).AddOptions();
        services.AddSingleton<IDataProtectionProvider, EphemeralDataProtectionProvider>();
        builder.RegisterTestAccountProviders();
        builder.TayOs.AddTestAccessAreas();
        builder.TayOs.AddAccountFeatures().AddAccountBindingClients();
        configure?.Invoke(builder.TayOs);
        services.RemoveAllKeyed<IMailboxCleanupWriter>(ConnectedAccountProviders.Graph);
        services.RemoveAllKeyed<IMailboxCleanupWriter>(ConnectedAccountProviders.Google);
        services.AddSingleton(MailHtml.Converter);
        // Leave out the scopes of the components a test doesn't register, so the features that need them aren't bound.
        services.AddSingleton(provider =>
        {
            var registered = provider.GetRequiredService<IOptions<ConnectedAccountScopeOptions>>().Value;
            var options = new ConnectedAccountScopeOptions();
            foreach (var request in registered.Requests.Where(request => request.Provider != ConnectedAccountProviders.Graph
                || ((registerCalendar || request.Access is not (CalendarAccountAccess.ReadId or CalendarAccountAccess.WriteId))
                    && (registerCalendarChanges || request.Access != CalendarAccountAccess.WriteId)
                    && (registerCleanup || request.Access != MailAccountAccess.WriteId))))
            {
                if (registered.Area(request.Access) is { } area)
                    options.RegisterAccessArea(area);
                options.Add(request.Provider, request.Access, request.Scopes, request.Features);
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
        var boundUser = TestAccountStores.User(user, new Dictionary<string, IProviderAccountStore>
        {
            [ConnectedAccountProviders.Graph] = _accounts[user],
            [ConnectedAccountProviders.Google] = _accounts[user]
        });
        boundUser.Features.Set<IUserChanges>(new OwnerUserChanges(user, _changes));
        services.AddSingleton<IAccountBindingClients>(sp => new AccountBindingClients(settings,
            refresher ?? new DelegatedTokenRefresher(), http, sp.GetRequiredService<CredentialAccountHttp>(),
            _time, sp.GetRequiredService<CredentialAccessTokens>()));
        var provider = services.BuildServiceProvider();
        var grants = new UserAccountGrants(boundUser, new AccountConnections(boundUser, provider.GetServices<AccountProviderDefinition>()), provider);
        boundUser.Features.Set<IUserAccountGrants>(grants);
        return new(grants, boundUser);
    }

    private sealed record TestResolver(UserAccountGrants Grants, ITayOsUser User)
    {
        public async Task<IConnectedAccount?> GetAsync(string alias, CancellationToken ct) => (await ResolveAsync(alias, ct)).Account;

        public async Task<(IConnectedAccount? Account, bool ProviderUnavailable)> ResolveAsync(string alias, CancellationToken ct)
        {
            var (account, status, _) = await Grants.ResolveAsync(alias, null, ct);
            return (account, status == AccountGrantBindingStatus.ProviderUnavailable);
        }
    }

    internal interface IUnsupportedFeature;

    private sealed class OtherProviderRow : ProviderAccountRow;

    private sealed class UncoveredFeature;
    private sealed class RegisteredAreaFeature;
    private sealed class UnregisteredAreaFeature;

    private sealed class AddAreaFeatures : IFeatureProvider<IAccountFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            context.Bind(() => new RegisteredAreaFeature());
            context.Host.Features.Set(new UnregisteredAreaFeature());
            return next();
        }
    }

    private sealed class DenyFirstCalendarWrites : IFeatureProvider<IAccountFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            if (context.Host.Alias == "alias-1")
            {
                context.Deny<ICalendarWriteFeature>();
            }
            return next();
        }
    }

    private sealed class LoosenDataUse : IFeatureProvider<IAccountFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            context.Host.Features.Set(new AccountDataUse(ModelUse.Allowed));
            return next();
        }
    }

    private sealed class WrapCalendarReads : IFeatureProvider<IAccountFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            if (context.Host.Features.Get<ICalendarReadFeature>() is { } inner)
            {
                context.Host.Features.Set<ICalendarReadFeature>(new WrappedCalendar(inner));
            }
            return next();
        }
    }

    private sealed class WrappedCalendar(ICalendarReadFeature inner) : ICalendarReadFeature
    {
        public ICalendarReadFeature Inner => inner;

        public Task<ProviderCalendar[]> ReadCalendarsAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken ct) =>
            inner.ReadCalendarsAsync(from, until, ct);
    }

    // An outer wrapper sets features the grant doesn't allow after the inner chain returns.
    private sealed class AddUngrantedFeatures : IFeatureProvider<IAccountFeatureContext>
    {
        public async ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            await next();
            context.Host.Features.Set(Substitute.For<ICalendarReadFeature>());
            context.Host.Features.Set(Substitute.For<ICalendarWriteFeature>());
            context.Host.Features.Set(new UncoveredFeature());
            context.Host.Features.Set(Substitute.For<IMailMoveFeature>());
            context.Deny<IMailMoveFeature>();
        }
    }

    private sealed class StubTransport(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
