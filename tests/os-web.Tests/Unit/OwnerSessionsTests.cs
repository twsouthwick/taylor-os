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
        // Arrange
        var sessions = new OwnerSessions(Options.Create(new CircuitOptions()), new FakeTimeProvider());
        var owner = Guid.NewGuid();
        var sessionId = await sessions.StoreAsync(Ticket(owner));
        var tab = Connection("tab");
        sessions.Connect(sessionId, tab);
        sessions.RegisterCircuit("circuit", owner, sessionId, tab.ConnectionId);
        var ownedBeforeSignOut = sessions.OwnsCircuit("circuit", owner, sessionId);
        var otherSession = await sessions.StoreAsync(Ticket(owner));

        // Act
        await sessions.RemoveAsync(sessionId);

        // Assert
        Assert.True(ownedBeforeSignOut);
        tab.Received(1).Abort();
        Assert.Null(await sessions.RetrieveAsync(sessionId));
        Assert.False(sessions.OwnsCircuit("circuit", owner, sessionId));
        Assert.False(sessions.Connect(sessionId, Connection("late")));
        Assert.True(sessions.IsActive(otherSession));
    }

    [Fact]
    public async Task AStoredSessionBindsTheTicketAndCircuitToTheOwner()
    {
        // Arrange
        var sessions = new OwnerSessions(Options.Create(new CircuitOptions()), new FakeTimeProvider());
        var owner = Guid.NewGuid();
        var sessionId = await sessions.StoreAsync(Ticket(owner));
        var tab = Connection("tab");
        sessions.RegisterCircuit("circuit", owner, sessionId, tab.ConnectionId);

        // Act
        var connected = sessions.Connect(sessionId, tab);

        // Assert
        Assert.True(connected);
        Assert.Equal(sessionId, OwnerSessions.GetSessionId((await sessions.RetrieveAsync(sessionId))!.Principal));
        Assert.True(sessions.OwnsCircuit("circuit", owner, sessionId));
    }

    [Fact]
    public async Task ChangingOwnersEndsOldCircuitsAndReplacesTheTicket()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var sessions = new OwnerSessions(Options.Create(new CircuitOptions()), clock);
        var owner = Guid.NewGuid();
        var session = await sessions.StoreAsync(Ticket(owner));
        var tab = Connection("tab");
        sessions.Connect(session, tab);
        sessions.RegisterCircuit("circuit", owner, session, tab.ConnectionId);
        var replacement = Guid.NewGuid();

        // Act
        await sessions.RenewAsync(session, Ticket(replacement));

        // Assert
        tab.Received(1).Abort();
        Assert.False(sessions.OwnsCircuit("circuit", owner, session));
        Assert.Equal(replacement, OwnerIdentity.GetOwnerId((await sessions.RetrieveAsync(session))!.Principal));
    }

    [Fact]
    public async Task ARenewedSessionExpires()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var sessions = new OwnerSessions(Options.Create(new CircuitOptions()), clock);
        var session = await sessions.StoreAsync(Ticket(Guid.NewGuid()));
        await sessions.RenewAsync(session, Ticket(Guid.NewGuid()));
        clock.Advance(OidcSignIn.SessionLifetime);

        // Act
        var active = sessions.IsActive(session);

        // Assert
        Assert.False(active);
    }

    [Fact]
    public async Task TheRetentionLimitDoesNotEvictAttachedCircuits()
    {
        // Arrange
        var sessions = LimitedSessions(new FakeTimeProvider());
        var owner = Guid.NewGuid();
        var sessionId = await sessions.StoreAsync(Ticket(owner));
        sessions.RegisterCircuit("circuit-0", owner, sessionId, "connection-0");
        sessions.RegisterCircuit("circuit-1", owner, sessionId, "connection-1");

        // Act
        sessions.RegisterCircuit("circuit-2", owner, sessionId, "connection-2");

        // Assert
        Assert.Equal(3, sessions.CircuitCount);
    }

    [Fact]
    public async Task DisconnectingOverTheRetentionLimitEvictsTheOldestCircuit()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var sessions = LimitedSessions(clock);
        var owner = Guid.NewGuid();
        var sessionId = await sessions.StoreAsync(Ticket(owner));
        for (var i = 0; i < 3; i++)
        {
            sessions.RegisterCircuit($"circuit-{i}", owner, sessionId, $"connection-{i}");
        }
        for (var i = 0; i < 2; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            sessions.Disconnect(sessionId, $"connection-{i}", $"circuit-{i}");
        }
        clock.Advance(TimeSpan.FromSeconds(1));

        // Act
        sessions.Disconnect(sessionId, "connection-2", "circuit-2");

        // Assert
        Assert.Equal(2, sessions.CircuitCount);
        Assert.False(sessions.OwnsCircuit("circuit-0", owner, sessionId));
        Assert.True(sessions.OwnsCircuit("circuit-1", owner, sessionId));
    }

    [Fact]
    public async Task TheRegistryExpiresDetachedCircuitsWithoutExpiringResumedCircuits()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var sessions = LimitedSessions(clock);
        var owner = Guid.NewGuid();
        var sessionId = await sessions.StoreAsync(Ticket(owner));
        for (var i = 0; i < 3; i++)
        {
            sessions.RegisterCircuit($"circuit-{i}", owner, sessionId, $"connection-{i}");
        }
        for (var i = 0; i < 3; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            sessions.Disconnect(sessionId, $"connection-{i}", $"circuit-{i}");
        }
        sessions.AttachCircuit("circuit-2", "connection-new");
        var ownedBeforeExpiry = sessions.OwnsCircuit("circuit-1", owner, sessionId);
        clock.Advance(TimeSpan.FromMinutes(10));

        // Act
        var ownsDetached = sessions.OwnsCircuit("circuit-1", owner, sessionId);

        // Assert
        Assert.True(ownedBeforeExpiry);
        Assert.False(ownsDetached);
        Assert.True(sessions.OwnsCircuit("circuit-2", owner, sessionId));
        Assert.False(sessions.OwnsCircuit("circuit-2", Guid.NewGuid(), sessionId));
        Assert.Equal(1, sessions.CircuitCount);
    }

    private static OwnerSessions LimitedSessions(FakeTimeProvider clock) => new(Options.Create(new CircuitOptions
    {
        DisconnectedCircuitMaxRetained = 1,
        PersistedCircuitInMemoryMaxRetained = 1,
        DisconnectedCircuitRetentionPeriod = TimeSpan.FromMinutes(1),
        PersistedCircuitInMemoryRetentionPeriod = TimeSpan.FromMinutes(9)
    }), clock);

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
