using System.Net;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class ConnectedAccountOAuthTests
{
    [Fact]
    public async Task ConnectRejectsDisabledProviderWrongOriginAndMissingAntiforgery()
    {
        var store = Substitute.For<IConnectedAccountStore>();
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
    [InlineData("wrong origin")]
    [InlineData("missing correlation")]
    [InlineData("tampered state")]
    [InlineData("changed session")]
    [InlineData("revoked session")]
    [InlineData("expired state")]
    public async Task InvalidCallbackIsRejectedBeforeExchange(string failure)
    {
        var store = Substitute.For<IConnectedAccountStore>();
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

        Assert.Equal("/?accounts=failed", result);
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
        var store = Substitute.For<IConnectedAccountStore>();
        var clock = new FakeTimeProvider();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, clock, provider);
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        using var other = await test.SignInAsync(Guid.NewGuid());
        var mailbox = test.Provider.Seed(ownerId, "provider-subject", "shared@example.test");
        var target = new ReconnectTarget(Guid.NewGuid().ToString("N"), Guid.NewGuid());
        var profile = new ProviderAccount("provider-subject", "shared@example.test");
        var tokens = new DelegatedTokens("synthetic-access-reconnect", "synthetic-refresh-reconnect",
            clock.GetUtcNow().AddHours(1), test.Registration.ClientId);
        store.GetReconnectTargetAsync(ownerId, provider, target.Id, Arg.Any<CancellationToken>()).Returns(target);
        var capabilities = test.Registration.CalendarScopeList.Length > 0
            ? ConnectedAccountCapabilities.Mail | ConnectedAccountCapabilities.Calendar : ConnectedAccountCapabilities.Mail;
        store.SaveAsync(ownerId, provider, target, profile, tokens, Arg.Any<CancellationToken>(), false, capabilities).Returns("reconnected");

        var path = $"/auth/accounts/{provider}/reconnect/{target.Id}";
        using var denied = await other.PostAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        var start = await test.BeginAsync(owner, path);
        Assert.Equal("/?accounts=reconnected", await owner.CallbackAsync(test.Authorize(start, mailbox, "reconnect")));

        await store.Received(1).GetReconnectTargetAsync(ownerId, provider, target.Id, Arg.Any<CancellationToken>());
        await store.Received(1).GetReconnectTargetAsync(other.Session.OwnerId, provider, target.Id, Arg.Any<CancellationToken>());
        await store.Received(1).SaveAsync(ownerId, provider, target, profile, tokens, Arg.Any<CancellationToken>(), false, capabilities);
        Assert.Equal(3, store.ReceivedCalls().Count());
        var session = await owner.ReadSessionAsync();
        Assert.Equal(owner.Session.SessionId, session.SessionId);
        Assert.Equal(ownerId, session.OwnerId);
    }

    [Theory]
    [InlineData("graph", "Mail.ReadWrite")]
    [InlineData("google", "https://www.googleapis.com/auth/gmail.modify")]
    public async Task EnablingCleanupExplicitlyRequestsTheWriteScopeAndSavesOnlyWhenGranted(string provider, string cleanupScope)
    {
        var store = Substitute.For<IConnectedAccountStore>();
        var clock = new FakeTimeProvider();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, clock, provider);
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        var mailbox = test.Provider.Seed(ownerId, "provider-subject", "cleanup@example.test");
        var target = new ReconnectTarget(Guid.NewGuid().ToString("N"), Guid.NewGuid());
        store.GetReconnectTargetAsync(ownerId, provider, target.Id, Arg.Any<CancellationToken>()).Returns(target);
        store.SaveAsync(ownerId, provider, target, Arg.Any<ProviderAccount>(), Arg.Any<DelegatedTokens>(), Arg.Any<CancellationToken>(), true, Arg.Any<ConnectedAccountCapabilities>())
            .Returns("reconnected");
        var path = $"/auth/accounts/{provider}/enable-cleanup/{target.Id}";
        string[] scopes = [.. test.Registration.Scopes, cleanupScope];
        var granted = string.Join(' ', scopes);

        // Without the write scope in the grant nothing is saved, so cleanup stays off.
        var readOnly = await test.BeginAsync(owner, path, scopes);
        Assert.Equal("/?accounts=failed", await owner.CallbackAsync(test.Authorize(readOnly, mailbox, "read-only",
            scope: string.Join(' ', test.Registration.Scopes))));
        // A callback that omits the scope list can't show the write scope either.
        var implicitScope = await test.BeginAsync(owner, path, scopes);
        Assert.Equal("/?accounts=failed", await owner.CallbackAsync(test.Authorize(implicitScope, mailbox, "implicit")));
        await store.DidNotReceiveWithAnyArgs().SaveAsync(default, default!, default, default!, default!, default, default, default);

        var start = await test.BeginAsync(owner, path, scopes);
        Assert.Equal("/?accounts=cleanup-enabled", await owner.CallbackAsync(test.Authorize(start, mailbox, "write", scope: granted)));
        await store.Received(1).SaveAsync(ownerId, provider, target, Arg.Any<ProviderAccount>(), Arg.Any<DelegatedTokens>(),
            Arg.Any<CancellationToken>(), true, Arg.Any<ConnectedAccountCapabilities>());

        // An ordinary reconnect never asks for, or turns on, cleanup.
        store.ClearReceivedCalls();
        var reconnect = await test.BeginAsync(owner, $"/auth/accounts/{provider}/reconnect/{target.Id}");
        await owner.CallbackAsync(test.Authorize(reconnect, mailbox, "plain", scope: granted));
        await store.Received(1).SaveAsync(ownerId, provider, target, Arg.Any<ProviderAccount>(), Arg.Any<DelegatedTokens>(),
            Arg.Any<CancellationToken>(), false, Arg.Any<ConnectedAccountCapabilities>());
    }

    [Fact]
    public async Task ConnectRequestsMailAndCalendarTogetherAndAGrantWithoutCalendarConnectsMailOnly()
    {
        var store = Substitute.For<IConnectedAccountStore>();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider(), "graph");
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        var mailbox = test.Provider.Seed(ownerId, "provider-subject", "both@example.test");
        store.SaveAsync(ownerId, "graph", null, Arg.Any<ProviderAccount>(), Arg.Any<DelegatedTokens>(), Arg.Any<CancellationToken>(),
            false, Arg.Any<ConnectedAccountCapabilities>()).Returns("connected");
        Assert.Contains("Mail.Read", test.Registration.Scopes);
        Assert.Contains("Calendars.ReadWrite", test.Registration.Scopes);

        var full = await test.BeginAsync(owner, "/auth/accounts/graph/connect");
        Assert.Equal("/?accounts=connected", await owner.CallbackAsync(test.Authorize(full, mailbox, "full",
            scope: "openid profile email https://graph.microsoft.com/Mail.Read https://graph.microsoft.com/Calendars.ReadWrite")));
        var mailOnly = await test.BeginAsync(owner, "/auth/accounts/graph/connect");
        Assert.Equal("/?accounts=connected", await owner.CallbackAsync(test.Authorize(mailOnly, mailbox, "mail-only",
            scope: "openid profile email Mail.Read")));

        Received.InOrder(() =>
        {
            store.SaveAsync(ownerId, "graph", null, Arg.Any<ProviderAccount>(), Arg.Any<DelegatedTokens>(), Arg.Any<CancellationToken>(),
                false, ConnectedAccountCapabilities.Mail | ConnectedAccountCapabilities.Calendar);
            store.SaveAsync(ownerId, "graph", null, Arg.Any<ProviderAccount>(), Arg.Any<DelegatedTokens>(), Arg.Any<CancellationToken>(),
                false, ConnectedAccountCapabilities.Mail);
        });
    }

    [Fact]
    public async Task PartialDelegatedGrantDoesNotReachStorage()
    {
        var store = Substitute.For<IConnectedAccountStore>();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider());
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        var mailbox = test.Provider.Seed(ownerId, "synthetic-subject", "synthetic mailbox");
        var start = await test.BeginAsync(owner, "/auth/accounts/google/connect");

        Assert.Equal("/?accounts=failed", await owner.CallbackAsync(test.Authorize(start, mailbox, "partial", scope: "openid email")));
        Assert.Equal(1, test.Provider.ExchangeAttempts);
        Assert.Empty(store.ReceivedCalls());
    }

    [Theory]
    [InlineData(nameof(EmailProviderFailure.ReconnectRequired))]
    [InlineData(nameof(EmailProviderFailure.Throttled))]
    [InlineData(nameof(EmailProviderFailure.Transient))]
    [InlineData(nameof(EmailProviderFailure.CursorExpired))]
    public async Task ProviderFailureDoesNotReplaceGrant(string failure)
    {
        var store = Substitute.For<IConnectedAccountStore>();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider());
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        var mailbox = test.Provider.Seed(ownerId, "synthetic-subject", "synthetic mailbox");
        test.Provider.SetFailure(mailbox, Enum.Parse<EmailProviderFailure>(failure));
        var target = new ReconnectTarget(Guid.NewGuid().ToString("N"), Guid.NewGuid());
        store.GetReconnectTargetAsync(ownerId, "google", target.Id, Arg.Any<CancellationToken>()).Returns(target);
        var start = await test.BeginAsync(owner, $"/auth/accounts/google/reconnect/{target.Id}");

        Assert.Equal("/?accounts=failed", await owner.CallbackAsync(test.Authorize(start, mailbox, "failed-reconnect")));
        Assert.Equal(1, test.Provider.ExchangeAttempts);
        Assert.Single(store.ReceivedCalls()); // Only the reconnect lookup, never SaveAsync.
    }

    [Fact]
    public async Task RemoveChecksAntiforgeryAndUsesSignedInOwner()
    {
        var store = Substitute.For<IConnectedAccountStore>();
        await using var test = await ConnectedAccountTestHost.StartAsync(store, new FakeTimeProvider());
        var ownerId = Guid.NewGuid();
        using var owner = await test.SignInAsync(ownerId);
        using var other = await test.SignInAsync(Guid.NewGuid());
        var id = Guid.NewGuid().ToString("N");
        store.RemoveAsync(ownerId, id, Arg.Any<CancellationToken>()).Returns("google");
        store.RemoveAsync(other.Session.OwnerId, id, Arg.Any<CancellationToken>()).Returns((string?)null);
        var path = $"/auth/accounts/remove/{id}";

        using var noAntiforgery = await owner.PostAsync(path, includeAntiforgery: false);
        Assert.Equal(HttpStatusCode.BadRequest, noAntiforgery.StatusCode);
        Assert.Empty(store.ReceivedCalls());
        using var notOwned = await other.PostAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, notOwned.StatusCode);
        using var removed = await owner.PostAsync(path);
        Assert.Equal("/?accounts=removed-google", removed.Headers.Location?.OriginalString);
        await store.Received(1).RemoveAsync(ownerId, id, Arg.Any<CancellationToken>());
        await store.Received(1).RemoveAsync(other.Session.OwnerId, id, Arg.Any<CancellationToken>());
        Assert.Equal(0, test.Provider.ExchangeAttempts);
    }
}
