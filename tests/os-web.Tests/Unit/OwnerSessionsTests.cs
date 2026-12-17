using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class OwnerSessionsTests
{
    [Fact]
    public async Task SignOutRemovesOnlyTheRevokedSessionAndAbortsItsConnections()
    {
        var sessions = new OwnerSessions(Options.Create(new CircuitOptions()), new FakeTimeProvider());
        var owner = Guid.NewGuid();
        var sessionId = await sessions.StoreAsync(Ticket(owner));
        var ticket = await sessions.RetrieveAsync(sessionId);
        Assert.Equal(sessionId, OwnerSessions.GetSessionId(ticket!.Principal));
        var tab = Connection("tab");
        Assert.True(sessions.Connect(sessionId, tab));
        sessions.RegisterCircuit("circuit", owner, sessionId, tab.ConnectionId);
        Assert.True(sessions.OwnsCircuit("circuit", owner, sessionId));
        var otherSession = await sessions.StoreAsync(Ticket(owner));

        await sessions.RemoveAsync(sessionId);

        tab.Received(1).Abort();
        Assert.Null(await sessions.RetrieveAsync(sessionId));
        Assert.False(sessions.OwnsCircuit("circuit", owner, sessionId));
        Assert.False(sessions.Connect(sessionId, Connection("late")));
        Assert.True(sessions.IsActive(otherSession));
    }

    [Fact]
    public async Task ChangingOwnersEndsOldCircuitsAndRenewedSessionExpires()
    {
        var clock = new FakeTimeProvider();
        var sessions = new OwnerSessions(Options.Create(new CircuitOptions()), clock);
        var owner = Guid.NewGuid();
        var session = await sessions.StoreAsync(Ticket(owner));
        var tab = Connection("tab");
        Assert.True(sessions.Connect(session, tab));
        sessions.RegisterCircuit("circuit", owner, session, tab.ConnectionId);
        var replacement = Guid.NewGuid();

        await sessions.RenewAsync(session, Ticket(replacement));

        tab.Received(1).Abort();
        Assert.False(sessions.OwnsCircuit("circuit", owner, session));
        Assert.Equal(replacement, OwnerIdentity.GetOwnerId((await sessions.RetrieveAsync(session))!.Principal));
        clock.Advance(OidcSignIn.SessionLifetime);
        Assert.False(sessions.IsActive(session));
    }

    [Fact]
    public async Task CircuitRegistryForgetsCircuitsBlazorCanNoLongerReconnectOrResume()
    {
        var clock = new FakeTimeProvider();
        var options = new CircuitOptions
        {
            DisconnectedCircuitMaxRetained = 1,
            PersistedCircuitInMemoryMaxRetained = 1,
            DisconnectedCircuitRetentionPeriod = TimeSpan.FromMinutes(1),
            PersistedCircuitInMemoryRetentionPeriod = TimeSpan.FromMinutes(9)
        };
        var sessions = new OwnerSessions(Options.Create(options), clock);
        var owner = Guid.NewGuid();
        var sessionId = await sessions.StoreAsync(Ticket(owner));
        for (var i = 0; i < 3; i++)
        {
            sessions.RegisterCircuit($"circuit-{i}", owner, sessionId, $"connection-{i}");
        }

        Assert.Equal(3, sessions.CircuitCount);
        for (var i = 0; i < 3; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            sessions.Disconnect(sessionId, $"connection-{i}", $"circuit-{i}");
        }

        Assert.Equal(2, sessions.CircuitCount);
        Assert.False(sessions.OwnsCircuit("circuit-0", owner, sessionId));
        Assert.True(sessions.OwnsCircuit("circuit-1", owner, sessionId));
        sessions.AttachCircuit("circuit-2", "connection-new");
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.False(sessions.OwnsCircuit("circuit-1", owner, sessionId));
        Assert.True(sessions.OwnsCircuit("circuit-2", owner, sessionId));
        Assert.False(sessions.OwnsCircuit("circuit-2", Guid.NewGuid(), sessionId));
        Assert.Equal(1, sessions.CircuitCount);
    }

    internal static AuthenticationTicket Ticket(Guid owner) => new(
        new ClaimsPrincipal(new ClaimsIdentity([new Claim(OwnerIdentity.ClaimType, owner.ToString())], "Test")),
        new AuthenticationProperties(), OidcSignIn.CookieScheme);

    private static HubCallerContext Connection(string id)
    {
        var tab = Substitute.For<HubCallerContext>();
        tab.ConnectionId.Returns(id);
        return tab;
    }
}
