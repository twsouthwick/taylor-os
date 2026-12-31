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
        // Arrange
        Seed(Owner, "alias-1", provider, access);
        var resolver = CreateResolver();

        // Act
        var account = await resolver.GetAsync("alias-1", default);

        // Assert
        Assert.NotNull(account);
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
    }

    [Fact]
    public async Task AGoogleMessageLinkEscapesTheMessageId()
    {
        // Arrange
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail);
        var account = (await CreateResolver().GetAsync("alias-1", default))!;
        var links = account.Features.GetRequiredFeature<IMessageLinkFeature>();

        // Act
        var link = links.WebLink("id/1");

        // Assert
        Assert.Equal("https://mail.google.com/mail/#all/id%2F1", link);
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
        // Arrange
        Seed(Owner, "alias-1", ConnectedAccountProviders.Graph, Mail | Calendar | CalendarAccountAccess.Write);
        var resolver = CreateResolver(configure: tayOs => tayOs.AddFeatureProvider<IAccountFeatureContext, DenyFirstCalendarWrites>(order: 10));

        // Act
        var denied = (await resolver.GetAsync("alias-1", default))!;

        // Assert
        Assert.Null(denied.Features.Get<ICalendarWriteFeature>());
        Assert.True(denied.IsNotAllowed<ICalendarWriteFeature>());
        Assert.False(denied.Features.Get<AccountFeatureGrantRequirements>()?.Features.Contains(typeof(ICalendarWriteFeature)) == true);
        Assert.False(denied.IsNotAllowed<ICalendarReadFeature>());
        Assert.NotNull(denied.Features.Get<ICalendarReadFeature>());
        Assert.NotNull(denied.Features.Get<IInboxChangesFeature>());
    }

    [Fact]
    public async Task ASelectiveDenialLinkLeavesOtherAccountsFeaturesIntact()
    {
        // Arrange
        Seed(Owner, "alias-2", ConnectedAccountProviders.Graph, All);
        var resolver = CreateResolver(configure: tayOs => tayOs.AddFeatureProvider<IAccountFeatureContext, DenyFirstCalendarWrites>(order: 10));

        // Act
        var allowed = (await resolver.GetAsync("alias-2", default))!;

        // Assert
        Assert.NotNull(allowed.Features.Get<ICalendarWriteFeature>());
        Assert.Null(allowed.Features.Get<AccountFeatureDenials>());
    }

    [Theory]
    [InlineData(ConnectedAccountProviders.Google, true)]
    [InlineData(ConnectedAccountProviders.Graph, false)]
    public async Task AProvidersDataUsePolicyIsBoundOnItsAccountsAfterEveryProviderLink(string provider, bool restricted)
    {
        // Arrange
        Seed(Owner, "alias-1", provider, Mail);
        var policy = new AccountDataUse(ModelUse.Never, TimeSpan.FromHours(1));
        var resolver = CreateResolver(configure: tayOs => tayOs
            .AddAccountDataUse(ConnectedAccountProviders.Google, policy)
            .AddFeatureProvider<IAccountFeatureContext, LoosenDataUse>(order: int.MaxValue));

        // Act
        var account = (await resolver.GetAsync("alias-1", default))!;

        // Assert
        Assert.Equal(restricted ? policy : AccountDataUse.Unrestricted, account.DataUse);
        if (!restricted)
            Assert.Null(account.Features.Get<AccountDataUse>());
    }

    [Fact]
    public async Task ADecoratorLinkWrapsTheProvidersCalendarReads()
    {
        // Arrange
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail | Calendar);
        var resolver = CreateResolver(configure: tayOs => tayOs.AddFeatureProvider<IAccountFeatureContext, WrapCalendarReads>(order: 10));

        // Act
        var account = (await resolver.GetAsync("alias-1", default))!;

        // Assert
        var wrapped = Assert.IsType<WrappedCalendar>(account.Calendar);
        Assert.Equal("GoogleCalendarReadFeature", wrapped.Inner.GetType().Name);
    }

    [Fact]
    public async Task TheScopeFilterRunsLastAndKeepsMarkersAndUncoveredFeatures()
    {
        // Arrange
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail);
        var resolver = CreateResolver(configure: tayOs => tayOs.AddFeatureProvider<IAccountFeatureContext, AddUngrantedFeatures>(order: int.MinValue));

        // Act
        var account = (await resolver.GetAsync("alias-1", default))!;

        // Assert
        Assert.Null(account.Calendar);
        Assert.Null(account.CalendarWrites);
        Assert.NotNull(account.Features.Get<UncoveredFeature>());
        Assert.True(account.IsNotAllowed<IMailMoveFeature>());
        Assert.NotNull(account.Inbox);
    }

    [Theory]
    [InlineData(typeof(OtherProviderRow), true)]
    [InlineData(typeof(ProviderAccountRow), false)]
    [InlineData(typeof(object), false)]
    public void ProviderRowMatchesOnlyTheRowsExactType(Type requestedType, bool matches)
    {
        // Arrange
        var row = new OtherProviderRow { ProviderAccountId = "synthetic-subject" };
        var context = new AccountFeatureContext(Substitute.For<IConnectedAccount>(),
            Grant("alias-1", ConnectedAccountProviders.Graph, Mail) with { ProviderRow = row }, Substitute.For<IAccessTokenSource>(),
            new HttpClient(), new ConnectedAccountScopes(Options.Create(new ConnectedAccountScopeOptions())),
            new ServiceCollection().BuildServiceProvider(), isCurrentClient: true);

        // Act
        var result = requestedType == typeof(OtherProviderRow) ? context.ProviderRow<OtherProviderRow>()
            : requestedType == typeof(ProviderAccountRow) ? context.ProviderRow<ProviderAccountRow>()
            : context.ProviderRow<object>();

        // Assert
        Assert.Same(matches ? row : null, result);
    }

    [Fact]
    public async Task ProviderLinksStandAsideForOtherProvidersRows()
    {
        // Arrange
        Seed(Owner, "alias-1", ConnectedAccountProviders.Graph, Mail);
        _accounts[Owner].GetGrantAsync("alias-1", Arg.Any<CancellationToken>())
            .Returns(Grant("alias-1", ConnectedAccountProviders.Graph, Mail) with
            {
                ProviderRow = new OtherProviderRow { ProviderAccountId = "synthetic-subject" }
            });

        var resolver = CreateResolver();

        // Act
        var account = (await resolver.GetAsync("alias-1", default))!;

        // Assert
        Assert.Null(account.Inbox);
        Assert.Null(account.Conversations);
    }

    [Theory]
    [InlineData("own account", true)]
    [InlineData("other account", false)]
    [InlineData("other owner", false)]
    [InlineData("inbox", false)]
    public async Task TheAccountsChangeTokenFiresOnlyForItsOwnConnection(string change, bool expected)
    {
        // Arrange
        Seed(Owner, "alias-1", ConnectedAccountProviders.Graph, Mail, cleanupEnabled: false);
        var account = (await CreateResolver().GetAsync("alias-1", default))!;
        var (owner, topic) = change switch
        {
            "own account" => (Owner, ChangeTopic.Account("alias-1")),
            "other account" => (Owner, ChangeTopic.Account("alias-2")),
            "other owner" => (Guid.NewGuid(), ChangeTopic.Account("alias-1")),
            "inbox" => (Owner, MailChangeTopics.Inbox("alias-1")),
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };

        // Act
        _changes.Publish(owner, topic);

        // Assert
        Assert.Equal(expected, account.ChangeToken.HasChanged);
    }

    [Fact]
    public async Task RebindingAfterAnAccountChangeGetsAFreshToken()
    {
        // Arrange
        Seed(Owner, "alias-1", ConnectedAccountProviders.Graph, Mail);
        var resolver = CreateResolver();
        var before = (await resolver.GetAsync("alias-1", default))!;
        _changes.Publish(Owner, ChangeTopic.Account("alias-1"));

        // Act
        var rebound = (await resolver.GetAsync("alias-1", default))!;

        // Assert
        Assert.True(before.ChangeToken.HasChanged);
        Assert.False(rebound.ChangeToken.HasChanged);
    }

    [Fact]
    public async Task AChangeWhileTheGrantIsReadFiresTheBoundAccountsToken()
    {
        // Arrange
        Seed(Owner, "alias-1", ConnectedAccountProviders.Graph, Mail, cleanupEnabled: false);
        _accounts[Owner].When(accounts => accounts.GetGrantAsync("alias-1", Arg.Any<CancellationToken>()))
            .Do(_ => _changes.Publish(Owner, ChangeTopic.Account("alias-1")));

        var resolver = CreateResolver();

        // Act
        var account = (await resolver.GetAsync("alias-1", default))!;

        // Assert
        Assert.True(account.ChangeToken.HasChanged);
    }

    [Fact]
    public async Task FeaturesWhoseComponentsArentRegisteredAreNotBound()
    {
        // Arrange
        Seed(Owner, "alias-1", ConnectedAccountProviders.Graph, Mail | Calendar, cleanupEnabled: true);
        // Only Inbox sync registered its scopes, and no calendar reader or cleanup writer is available.
        var resolver = CreateResolver(registerCalendar: false, registerCleanup: false);

        // Act
        var account = (await resolver.GetAsync("alias-1", default))!;

        // Assert
        Assert.NotNull(account.Features.Get<IInboxChangesFeature>());
        Assert.Null(account.Features.Get<ICalendarReadFeature>());
        Assert.Null(account.Features.Get<ICalendarWriteFeature>());
        Assert.Null(account.Features.Get<IMailMoveFeature>());
    }

    [Fact]
    public async Task CalendarWritesNeedTheirScopeInTheCalendarGrant()
    {
        // Arrange
        Seed(Owner, "alias-1", ConnectedAccountProviders.Graph, All);
        // Calendar sync is registered, but calendar changes and their write scope aren't.
        var resolver = CreateResolver(registerCalendarChanges: false);

        // Act
        var account = (await resolver.GetAsync("alias-1", default))!;

        // Assert
        Assert.NotNull(account.Calendar);
        Assert.Null(account.CalendarWrites);
    }

    [Fact]
    public async Task GoogleAccountsDontSupportCalendarWrites()
    {
        // Arrange
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail | Calendar, cleanupEnabled: false);
        var resolver = CreateResolver();

        // Act
        var account = (await resolver.GetAsync("alias-1", default))!;

        // Assert
        Assert.Null(account.CalendarWrites);
        Assert.Equal("Google", account.Provider.CalendarLabel);
    }

    [Fact]
    public async Task AnAccountExposesOnlyItsBoundFeatures()
    {
        // Arrange
        Seed(Owner, "alias-1", ConnectedAccountProviders.Graph, Mail, cleanupEnabled: false);
        var resolver = CreateResolver();

        // Act
        var account = (await resolver.GetAsync("alias-1", default))!;

        // Assert
        Assert.Null(account.Cleanup);
        Assert.Null(account.Features.Get<IUnsupportedFeature>());
        Assert.NotNull(account.Features.GetRequiredFeature<IInboxChangesFeature>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequiringAnUnboundFeatureThrows(bool denied)
    {
        // Arrange
        Seed(Owner, "alias-1", ConnectedAccountProviders.Graph,
            denied ? Mail | Calendar | CalendarAccountAccess.Write : Mail);
        var resolver = CreateResolver(configure: tayOs =>
        {
            if (denied)
                tayOs.AddFeatureProvider<IAccountFeatureContext, DenyFirstCalendarWrites>(order: 10);
        });
        var account = (await resolver.GetAsync("alias-1", default))!;
        Action requireFeature = denied
            ? () => account.Features.GetRequiredFeature<ICalendarWriteFeature>()
            : () => account.Features.GetRequiredFeature<IMailMoveFeature>();

        // Act & Assert
        Assert.Throws<InvalidOperationException>(requireFeature);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EachOwnerBindsOnlyTheirOwnGrantForASharedAlias(bool bindMailOwner)
    {
        // Arrange
        var other = Guid.NewGuid();
        const string alias = "alias-1";
        var mail = Grant(alias, ConnectedAccountProviders.Graph, Mail);
        var calendar = Grant(alias, ConnectedAccountProviders.Graph, Calendar);
        _accounts[Owner].GetGrantAsync(alias, Arg.Any<CancellationToken>()).Returns(mail);
        _accounts[other].GetGrantAsync(alias, Arg.Any<CancellationToken>()).Returns(calendar);
        var user = CreateResolver(owner: bindMailOwner ? Owner : other).User;
        var grant = bindMailOwner ? mail : calendar;

        // Act
        var result = await user.BindAccountAsync(alias, grant.Revision, default);

        // Assert
        Assert.Equal(AccountGrantBindingStatus.Bound, result.Status);
        Assert.Equal(grant.Access, result.Account?.Access);
    }

    [Theory]
    [InlineData("alias-1", true)]
    [InlineData("alias-2", false)]
    [InlineData("missing", false)]
    public async Task AnUnresolvableAliasIndicatesWhetherItsProviderIsUnavailable(string alias, bool unavailable)
    {
        // Arrange
        Seed(Owner, "alias-1", "unknown", Mail, cleanupEnabled: false);
        _accounts[Owner].GetGrantAsync("alias-2", Arg.Any<CancellationToken>()).Returns(Grant("other-alias", ConnectedAccountProviders.Graph, Mail));
        var resolver = CreateResolver();

        // Act
        var result = await resolver.ResolveAsync(alias, default);

        // Assert
        Assert.Equal((null, unavailable), result);
    }

    [Fact]
    public async Task RemovingAStoredGrantPreventsResolvingItsAliasAgain()
    {
        // Arrange
        const string alias = "alias-1";
        Seed(Owner, alias, ConnectedAccountProviders.Google, Mail);
        var resolver = CreateResolver();
        var previous = await resolver.GetAsync(alias, default);
        _accounts[Owner].GetGrantAsync(alias, Arg.Any<CancellationToken>()).Returns((AccountGrant?)null);

        // Act
        var account = await resolver.GetAsync(alias, default);

        // Assert
        Assert.NotNull(previous);
        Assert.Null(account);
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MovesUseTheAccountsTokenAndRecheckAuthorizationBeforeSending(bool authorized)
    {
        // Arrange
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail, cleanupEnabled: true);
        _writer.MoveAsync(default!, default!, default!, default, default!, default!, default).ReturnsForAnyArgs(CleanupWriteResult.Moved);
        var move = (await CreateResolver().GetAsync("alias-1", default))!.Features.GetRequiredFeature<IMailMoveFeature>();
        List<bool> checks = [];

        // Act
        var result = await move.MoveAsync("message-1", GmailCleanupDestination.Archive,
            (retry, _) => { checks.Add(retry); return Task.FromResult(authorized); }, default);

        // Assert
        Assert.Equal(authorized ? CleanupWriteResult.Moved : null, result);
        Assert.Equal([false], checks);
        if (authorized)
        {
            await _writer.Received(1).MoveAsync(Arg.Any<HttpClient>(), "synthetic-access",
                "message-1", null, GmailCleanupDestination.Archive, Arg.Any<Func<CancellationToken, Task<bool>>>(), Arg.Any<CancellationToken>());
        }
        else
        {
            await _writer.DidNotReceiveWithAnyArgs().MoveAsync(default!, default!, default!, default, default!, default!, default);
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ARejectedMoveIsSentOnceMoreWithARefreshedTokenOnlyIfStillAuthorized(bool stillAuthorized, bool resent)
    {
        // Arrange
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail, cleanupEnabled: true);
        _writer.MoveAsync(Arg.Any<HttpClient>(), "synthetic-access", Arg.Any<string>(), "Label_1", Arg.Any<string>(),
            Arg.Any<Func<CancellationToken, Task<bool>>>(), Arg.Any<CancellationToken>()).Returns(CleanupWriteResult.ReconnectRequired);
        _writer.MoveAsync(Arg.Any<HttpClient>(), "synthetic-refreshed", Arg.Any<string>(), "Label_1", Arg.Any<string>(),
            Arg.Any<Func<CancellationToken, Task<bool>>>(), Arg.Any<CancellationToken>()).Returns(CleanupWriteResult.Moved);
        var move = (await CreateResolver(refresher: Refresher()).GetAsync("alias-1", default))!.Features.GetRequiredFeature<IMailMoveFeature>();
        List<bool> checks = [];

        // Act
        var result = await move.MoveAsync("message-1", "Label_1", GmailCleanupDestination.Archive,
            (retry, _) => { checks.Add(retry); return Task.FromResult(!retry || stillAuthorized); }, default);

        // Assert
        Assert.Equal(resent ? CleanupWriteResult.Moved : null, result);
        Assert.Equal([false, true], checks);
        await _writer.Received(resent ? 1 : 0).MoveAsync(Arg.Any<HttpClient>(), "synthetic-refreshed",
            Arg.Any<string>(), "Label_1", Arg.Any<string>(), Arg.Any<Func<CancellationToken, Task<bool>>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnUnconfirmedMoveIsNeverRetried()
    {
        // Arrange
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail, cleanupEnabled: true);
        _writer.MoveAsync(default!, default!, default!, default, default!, default!, default).ReturnsForAnyArgs(CleanupWriteResult.Unknown);
        var refresher = Refresher();
        var move = (await CreateResolver(refresher: refresher).GetAsync("alias-1", default))!.Features.GetRequiredFeature<IMailMoveFeature>();

        // Act
        var result = await move.MoveAsync("message-1", GmailCleanupDestination.Archive, (_, _) => Task.FromResult(true), default);

        // Assert
        Assert.Equal(CleanupWriteResult.Unknown, result);
        await _writer.ReceivedWithAnyArgs(1).MoveAsync(default!, default!, default!, default, default!, default!, default);
        await refresher.DidNotReceiveWithAnyArgs().RefreshAsync(default!, default!, default!, default, default);
    }

    [Fact]
    public async Task APreviouslyBoundMailFeatureCannotSendForARemovedAccount()
    {
        // Arrange
        const string alias = "alias-1";
        Seed(Owner, alias, ConnectedAccountProviders.Google, Mail, cleanupEnabled: true);
        var resolver = CreateResolver();
        var account = (await resolver.GetAsync(alias, default))!;
        var move = account.Features.GetRequiredFeature<IMailMoveFeature>();

        var store = _accounts[Owner];
        store.GetGrantAsync(alias, Arg.Any<CancellationToken>()).Returns((AccountGrant?)null);
        store.GetReconnectTargetAsync(alias, Arg.Any<CancellationToken>()).Returns((ReconnectTarget?)null);

        // Act
        var error = await Record.ExceptionAsync(() => move.MoveAsync("message-1", GmailCleanupDestination.Archive,
            (_, _) => Task.FromResult(true), default));

        // Assert
        var failure = Assert.IsType<AccountProviderException>(error);
        Assert.Equal(AccountProviderFailure.NotFound, failure.Failure);
        await _writer.DidNotReceiveWithAnyArgs().MoveAsync(default!, default!, default!, default, default!, default!, default);
    }

    [Fact]
    public async Task ARejectedConversationReadIsReauthorizedAndRetriedOnceWithARefreshedToken()
    {
        // Arrange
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

        // Act
        var messages = await conversations.ReadAsync(new TriageThread("t:thread-1", "thread-1", [new("message-1", 0, null)]),
            _ => { checks++; return Task.CompletedTask; }, default);

        // Assert
        Assert.Equal("hi", Assert.Single(messages).Body);
        Assert.Equal(["synthetic-access", "synthetic-refreshed"], tokens);
        // Around each token, and once more before the rejected token is renewed.
        Assert.Equal(5, checks);
    }

    [Fact]
    public async Task ARejectedReadIsRetriedOnceWithARefreshedToken()
    {
        // Arrange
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
        var calendar = account.Features.GetRequiredFeature<ICalendarReadFeature>();
        var from = _time.GetUtcNow();

        // Act
        var calendars = await calendar.ReadCalendarsAsync(from, from.AddDays(1), default);

        // Assert
        Assert.Empty(calendars);
        Assert.Equal(["synthetic-access", "synthetic-refreshed"], tokens);
    }

    [Fact]
    public async Task AnUnreadableTokenResponseIsReportedAsUnreadableCalendarData()
    {
        // Arrange
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Calendar, cleanupEnabled: false);
        var refresher = Substitute.For<IDelegatedTokenRefresher>();
        refresher.RefreshAsync(default!, default!, default!, default, default).ReturnsForAnyArgs(
            Task.FromException<DelegatedTokens>(new AccountProviderException(AccountProviderFailure.ReconnectRequired)
            {
                InvalidTokenResponsePath = "$.expires_in"
            }));
        _time.Advance(TimeSpan.FromMinutes(59));
        var calendar = (await CreateResolver(refresher: refresher).GetAsync("alias-1", default))!.Features.GetRequiredFeature<ICalendarReadFeature>();
        var from = _time.GetUtcNow();

        // Act
        var error = await Record.ExceptionAsync(() => calendar.ReadCalendarsAsync(from, from.AddDays(1), default));

        // Assert
        var failure = Assert.IsType<CalendarPayloadException>(error);
        Assert.Equal(("token", "$.expires_in"), (failure.Stage, failure.JsonPath));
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
