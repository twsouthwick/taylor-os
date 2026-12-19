using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class ConnectedAccountResolverTests
{
    private const ConnectedAccountCapabilities Mail = ConnectedAccountCapabilities.Mail;
    private const ConnectedAccountCapabilities Calendar = ConnectedAccountCapabilities.Calendar;
    private static readonly Guid Owner = Guid.NewGuid();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-19T12:00:00Z"));
    private readonly IConnectedAccountStore _accounts = Substitute.For<IConnectedAccountStore>();
    private readonly IMailboxCleanupWriter _writer = Substitute.For<IMailboxCleanupWriter>();

    public static TheoryData<string, int, bool, bool, bool, bool> Bindings()
    {
        var data = new TheoryData<string, int, bool, bool, bool, bool>();
        foreach (var provider in new[] { ConnectedAccountProviders.Graph, ConnectedAccountProviders.Google })
        {
            // provider, granted capabilities, CleanupEnabled => inbox, calendar, move
            data.Add(provider, (int)Mail, false, true, false, false);
            data.Add(provider, (int)Mail, true, true, false, true);
            data.Add(provider, (int)(Mail | Calendar), false, true, true, false);
            data.Add(provider, (int)(Mail | Calendar), true, true, true, true);
            data.Add(provider, (int)Calendar, true, false, true, false);
            data.Add(provider, (int)ConnectedAccountCapabilities.None, true, false, false, false);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Bindings))]
    public async Task BindsOnlyTheFeaturesTheGrantAndSettingsAllow(string provider, int capabilities,
        bool cleanupEnabled, bool inbox, bool calendar, bool move)
    {
        Seed(Owner, "alias-1", provider, (ConnectedAccountCapabilities)capabilities, cleanupEnabled);

        var account = Assert.IsAssignableFrom<IConnectedAccount>(await CreateResolver().GetAsync(Owner, "alias-1", default));

        Assert.Equal("alias-1", account.Alias);
        Assert.Equal(provider, account.Provider.Id);
        Assert.Equal(provider == ConnectedAccountProviders.Graph ? "Outlook" : "Gmail", account.Provider.Label);
        Assert.Equal("synthetic@example.test", account.DisplayName);
        Assert.Equal(inbox, account.Has<IInboxChangesFeature>());
        Assert.Equal(calendar, account.Has<ICalendarReadFeature>());
        Assert.Equal(move, account.Has<IMailMoveFeature>());
    }

    [Fact]
    public async Task FeaturesWhoseComponentsArentRegisteredAreNotBound()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Graph, Mail | Calendar, cleanupEnabled: true);

        // Only Inbox sync registered its scopes, and no calendar reader or cleanup writer is available.
        var account = (await CreateResolver(registerCalendar: false, registerCleanup: false).GetAsync(Owner, "alias-1", default))!;

        Assert.True(account.Has<IInboxChangesFeature>());
        Assert.False(account.Has<ICalendarReadFeature>());
        Assert.False(account.Has<IMailMoveFeature>());
    }

    [Fact]
    public async Task FeaturesAreReadOnlyOnceBound()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail, cleanupEnabled: false);

        var account = (await CreateResolver().GetAsync(Owner, "alias-1", default))!;

        Assert.True(account.Features.IsReadOnly);
        Assert.Throws<InvalidOperationException>(() => account.Features.Set(_writer));
        Assert.Throws<InvalidOperationException>(() => account.Features[typeof(IMailMoveFeature)] = null);
    }

    [Fact]
    public async Task AFeatureTheSettingsDontAllowNeedsAReconnect()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Graph, Mail, cleanupEnabled: false);
        var account = (await CreateResolver().GetAsync(Owner, "alias-1", default))!;

        var missing = Assert.Throws<AccountFeatureUnavailableException>(() => account.Require<IMailMoveFeature>());

        Assert.Equal(AccountFeatureUnavailableReason.NotAllowed, missing.Reason);
        Assert.Equal(typeof(IMailMoveFeature), missing.Feature);
        var failure = Assert.IsType<JobReconnectException>(missing.ToJobFailure());
        Assert.Equal("feature_not_allowed", failure.ErrorCode);
    }

    [Fact]
    public async Task AFeatureTheProviderDoesntSupportFailsPermanently()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail | Calendar, cleanupEnabled: true);
        var account = (await CreateResolver().GetAsync(Owner, "alias-1", default))!;

        var missing = Assert.Throws<AccountFeatureUnavailableException>(() => account.Require<IUnsupportedFeature>());

        Assert.Equal(AccountFeatureUnavailableReason.NotSupported, missing.Reason);
        var failure = Assert.IsType<JobFailedException>(missing.ToJobFailure());
        Assert.Equal("feature_not_supported", failure.ErrorCode);
        Assert.Equal("Gmail accounts don't support this.", failure.UserMessage);
    }

    [Fact]
    public async Task AccountsAreScopedToTheirOwnerAndNeverShared()
    {
        var other = Guid.NewGuid();
        Seed(Owner, "alias-1", ConnectedAccountProviders.Graph, Mail, cleanupEnabled: true);
        var resolver = CreateResolver();

        var first = (ConnectedAccount)(await resolver.GetAsync(Owner, "alias-1", default))!;
        var second = (ConnectedAccount)(await resolver.GetAsync(Owner, "alias-1", default))!;

        Assert.Null(await resolver.GetAsync(other, "alias-1", default));
        Assert.Equal(Owner, first.OwnerId);
        Assert.NotSame(first, second);
        Assert.NotSame(first.Require<IMailMoveFeature>(), second.Require<IMailMoveFeature>());
        await _accounts.Received(1).GetGrantAsync(other, "alias-1", Arg.Any<CancellationToken>());
        await _accounts.DidNotReceive().GetGrantAsync(Arg.Is<Guid>(id => id != Owner && id != other), Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnknownProvidersAndMismatchedAliasesResolveToNothing()
    {
        Seed(Owner, "alias-1", "unknown", Mail, cleanupEnabled: false);
        _accounts.GetGrantAsync(Owner, "alias-2", Arg.Any<CancellationToken>()).Returns(Grant("other-alias", ConnectedAccountProviders.Graph, Mail, false));
        var resolver = CreateResolver();

        Assert.Null(await resolver.GetAsync(Owner, "alias-1", default));
        Assert.Null(await resolver.GetAsync(Owner, "alias-2", default));
    }

    [Fact]
    public async Task MovesUseTheAccountsTokenAndRecheckAuthorizationBeforeSending()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail, cleanupEnabled: true);
        _writer.MoveAsync(default!, default!, default!, default!, default!, default).ReturnsForAnyArgs(CleanupWriteResult.Moved);
        var move = (await CreateResolver().GetAsync(Owner, "alias-1", default))!.Require<IMailMoveFeature>();
        List<bool> checks = [];

        Assert.Equal(CleanupWriteResult.Moved, await move.MoveAsync("message-1", CleanupGrouping.GmailArchive,
            (retry, _) => { checks.Add(retry); return Task.FromResult(true); }, default));
        Assert.Null(await move.MoveAsync("message-2", CleanupGrouping.GmailArchive, (_, _) => Task.FromResult(false), default));

        Assert.Equal([false], checks);
        await _writer.Received(1).MoveAsync(Arg.Any<HttpClient>(), ConnectedAccountProviders.Google, "synthetic-access",
            "message-1", CleanupGrouping.GmailArchive, Arg.Any<CancellationToken>());
        await _writer.DidNotReceive().MoveAsync(Arg.Any<HttpClient>(), Arg.Any<string>(), Arg.Any<string>(),
            "message-2", Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task ARejectedMoveIsSentOnceMoreWithARefreshedTokenOnlyIfStillAuthorized(bool stillAuthorized, bool resent)
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail, cleanupEnabled: true);
        _writer.MoveAsync(Arg.Any<HttpClient>(), Arg.Any<string>(), "synthetic-access", Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>()).Returns(CleanupWriteResult.ReconnectRequired);
        _writer.MoveAsync(Arg.Any<HttpClient>(), Arg.Any<string>(), "synthetic-refreshed", Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>()).Returns(CleanupWriteResult.Moved);
        var move = (await CreateResolver(refresher: Refresher()).GetAsync(Owner, "alias-1", default))!.Require<IMailMoveFeature>();
        List<bool> checks = [];

        var result = await move.MoveAsync("message-1", CleanupGrouping.GmailArchive,
            (retry, _) => { checks.Add(retry); return Task.FromResult(!retry || stillAuthorized); }, default);

        Assert.Equal(resent ? CleanupWriteResult.Moved : null, result);
        Assert.Equal([false, true], checks);
        await _writer.Received(resent ? 1 : 0).MoveAsync(Arg.Any<HttpClient>(), Arg.Any<string>(), "synthetic-refreshed",
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnUnconfirmedMoveIsNeverRetried()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Mail, cleanupEnabled: true);
        _writer.MoveAsync(default!, default!, default!, default!, default!, default).ReturnsForAnyArgs(CleanupWriteResult.Unknown);
        var refresher = Refresher();
        var move = (await CreateResolver(refresher: refresher).GetAsync(Owner, "alias-1", default))!.Require<IMailMoveFeature>();

        Assert.Equal(CleanupWriteResult.Unknown,
            await move.MoveAsync("message-1", CleanupGrouping.GmailArchive, (_, _) => Task.FromResult(true), default));

        await _writer.ReceivedWithAnyArgs(1).MoveAsync(default!, default!, default!, default!, default!, default);
        await refresher.DidNotReceiveWithAnyArgs().RefreshAsync(default!, default!, default!, default, default);
    }

    [Fact]
    public async Task ARejectedReadIsRetriedOnceWithARefreshedToken()
    {
        Seed(Owner, "alias-1", ConnectedAccountProviders.Google, Calendar, cleanupEnabled: false);
        var reader = Substitute.For<IGoogleCalendarProvider>();
        List<string> tokens = [];
        reader.ReadCalendarsAsync(default!, default!, default, default, default).ReturnsForAnyArgs(call =>
        {
            var token = call.Arg<DelegatedTokens>().AccessToken;
            tokens.Add(token);
            return token == "synthetic-access"
                ? Task.FromException<OutlookCalendar[]>(new EmailProviderException(EmailProviderFailure.ReconnectRequired))
                : Task.FromResult<OutlookCalendar[]>([]);
        });
        var account = (await CreateResolver(refresher: Refresher(), googleCalendar: reader).GetAsync(Owner, "alias-1", default))!;

        Assert.Empty(await account.Require<ICalendarReadFeature>().ReadCalendarsAsync(_time.GetUtcNow(), _time.GetUtcNow().AddDays(1), default));

        Assert.Equal(["synthetic-access", "synthetic-refreshed"], tokens);
    }

    private IDelegatedTokenRefresher Refresher()
    {
        var refresher = Substitute.For<IDelegatedTokenRefresher>();
        refresher.RefreshAsync(default!, default!, default!, default, default).ReturnsForAnyArgs(call =>
            call.Arg<DelegatedTokens>() with { AccessToken = "synthetic-refreshed", ExpiresAtUtc = _time.GetUtcNow().AddHours(1) });
        return refresher;
    }

    private void Seed(Guid owner, string alias, string provider, ConnectedAccountCapabilities capabilities, bool cleanupEnabled) =>
        _accounts.GetGrantAsync(owner, alias, Arg.Any<CancellationToken>()).Returns(Grant(alias, provider, capabilities, cleanupEnabled));

    private MailboxGrant Grant(string alias, string provider, ConnectedAccountCapabilities capabilities, bool cleanupEnabled) =>
        new(alias, provider, "synthetic-subject", Guid.NewGuid(),
            new DelegatedTokens("synthetic-access", "synthetic-refresh", _time.GetUtcNow().AddHours(1), "synthetic-client.apps.googleusercontent.com"), [],
            cleanupEnabled, capabilities, "synthetic@example.test");

    private ConnectedAccountResolver CreateResolver(bool registerCalendar = true, bool registerCleanup = true,
        IDelegatedTokenRefresher? refresher = null, IGoogleCalendarProvider? googleCalendar = null)
    {
        var services = new ServiceCollection().AddSingleton<TimeProvider>(_time).AddOptions();
        services.AddSingleton<ConnectedAccountScopes>();
        services.AddKeyedSingleton<IAccountProvider, GraphAccountProvider>(ConnectedAccountProviders.Graph);
        services.AddKeyedSingleton<IAccountProvider, GoogleAccountProvider>(ConnectedAccountProviders.Google);
        SyncInboxJobHandler.AddConnectedAccountScopes(services);
        if (registerCalendar)
        {
            SyncCalendarJobHandler.AddConnectedAccountScopes(services);
            services.AddSingleton(Substitute.For<IOutlookCalendarProvider>());
            services.AddSingleton(googleCalendar ?? Substitute.For<IGoogleCalendarProvider>());
        }
        if (registerCleanup)
        {
            MailboxCleanupWriter.AddConnectedAccountScopes(services);
            services.AddSingleton(_writer);
        }
        var provider = services.BuildServiceProvider();
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient());
        var settings = new ConnectedAccountSettings(key => key switch
        {
            "GOOGLE_CLIENT_ID" => "synthetic-client.apps.googleusercontent.com",
            "GOOGLE_CLIENT_SECRET" => "synthetic-secret",
            "TAYOS_CONNECTED_ACCOUNTS_ORIGIN" => "https://tayos.example.test",
            _ => null
        });
        return new ConnectedAccountResolver(_accounts, settings,
            provider.GetRequiredService<ConnectedAccountScopes>(), refresher ?? new DelegatedTokenRefresher(), http, provider, _time,
            NullLogger<ConnectedAccountResolver>.Instance);
    }

    internal interface IUnsupportedFeature;
}
