using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace TayOs.Services;

/// <summary>
/// Server-side sign-in sessions and the Blazor circuits bound to them. The browser cookie carries
/// only a session key, so signing out (or a restart, since state is in-process) ends the session
/// for every tab: its hub connections are aborted and its circuits can no longer be reconnected.
/// </summary>
internal sealed class OwnerSessions(IOptions<CircuitOptions> circuitOptions, TimeProvider time) : ITicketStore
{
    internal const string SessionClaimType = "taylor-os-session";
    internal const int MaxSessions = 10_000;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CircuitEntry> _circuits = new(StringComparer.Ordinal);

    // A detached circuit can be reconnected while Blazor retains it, then resumed from persisted state.
    private TimeSpan DetachedLifetime =>
        circuitOptions.Value.DisconnectedCircuitRetentionPeriod + circuitOptions.Value.PersistedCircuitInMemoryRetentionPeriod;

    private int MaxDetachedCircuits =>
        circuitOptions.Value.DisconnectedCircuitMaxRetained + circuitOptions.Value.PersistedCircuitInMemoryMaxRetained;

    internal int CircuitCount
    {
        get
        {
            lock (_gate)
            {
                return _circuits.Count;
            }
        }
    }

    public static string? GetSessionId(ClaimsPrincipal principal) =>
        principal.FindAll(SessionClaimType).Take(2).ToArray() is [{ Value.Length: > 0 } claim] ? claim.Value : null;

    public Task<string> StoreAsync(AuthenticationTicket ticket)
    {
        var key = Guid.NewGuid().ToString("N");
        Stamp(ticket, key);
        List<HubCallerContext> evicted = [];
        lock (_gate)
        {
            PruneSessions(evicted);
            if (_sessions.Count >= MaxSessions)
            {
                var oldest = _sessions.MinBy(pair => pair.Value.ExpiresAt).Key;
                RemoveSession(oldest, evicted);
            }

            _sessions[key] = new Session(ticket, ExpiresAt(ticket));
        }

        Abort(evicted);
        return Task.FromResult(key);
    }

    public Task RenewAsync(string key, AuthenticationTicket ticket)
    {
        Stamp(ticket, key);
        List<HubCallerContext> replaced = [];
        lock (_gate)
        {
            if (_sessions.TryGetValue(key, out var session))
            {
                if (OwnerIdentity.GetOwnerId(session.Ticket.Principal) != OwnerIdentity.GetOwnerId(ticket.Principal))
                {
                    // Signing in as someone else over an existing cookie must not hand them the old owner's tabs.
                    RemoveSession(key, replaced);
                    session = new Session(ticket, ExpiresAt(ticket));
                }

                _sessions[key] = session with { Ticket = ticket, ExpiresAt = ExpiresAt(ticket) };
            }
        }

        Abort(replaced);
        return Task.CompletedTask;
    }

    public Task<AuthenticationTicket?> RetrieveAsync(string key) =>
        Task.FromResult(IsActive(key, out var ticket) ? ticket : null);

    public Task RemoveAsync(string key)
    {
        Revoke(key);
        return Task.CompletedTask;
    }

    public bool IsActive(string sessionId) => IsActive(sessionId, out _);

    public void Revoke(string sessionId)
    {
        List<HubCallerContext> connections = [];
        lock (_gate)
        {
            RemoveSession(sessionId, connections);
        }

        Abort(connections);
    }

    public bool Connect(string sessionId, HubCallerContext connection)
    {
        lock (_gate)
        {
            if (!TryGetLiveSession(sessionId, out var session))
            {
                return false;
            }

            session.Connections[connection.ConnectionId] = connection;
            return true;
        }
    }

    public void Disconnect(string sessionId, string connectionId, string? circuitId)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out var session))
            {
                session.Connections.Remove(connectionId);
            }

            if (circuitId is not null && _circuits.TryGetValue(circuitId, out var circuit) && circuit.ConnectionId == connectionId)
            {
                _circuits[circuitId] = circuit with { ConnectionId = null, DetachedAt = time.GetUtcNow() };
                PruneCircuits();
            }
        }
    }

    public void RegisterCircuit(string circuitId, Guid ownerId, string sessionId, string connectionId)
    {
        lock (_gate)
        {
            if (TryGetLiveSession(sessionId, out _))
            {
                _circuits[circuitId] = new CircuitEntry(ownerId, sessionId, connectionId, null);
                PruneCircuits();
            }
        }
    }

    public void AttachCircuit(string circuitId, string connectionId)
    {
        lock (_gate)
        {
            if (_circuits.TryGetValue(circuitId, out var circuit))
            {
                _circuits[circuitId] = circuit with { ConnectionId = connectionId, DetachedAt = null };
            }
        }
    }

    public void RemoveCircuit(string circuitId)
    {
        lock (_gate)
        {
            _circuits.Remove(circuitId);
        }
    }

    public bool OwnsCircuit(string circuitId, Guid ownerId, string sessionId)
    {
        lock (_gate)
        {
            if (!_circuits.TryGetValue(circuitId, out var circuit))
            {
                return false;
            }

            if (circuit.DetachedAt is { } detachedAt && detachedAt + DetachedLifetime <= time.GetUtcNow())
            {
                _circuits.Remove(circuitId);
                return false;
            }

            return circuit.OwnerId == ownerId && circuit.SessionId == sessionId && TryGetLiveSession(sessionId, out _);
        }
    }

    private bool IsActive(string sessionId, out AuthenticationTicket? ticket)
    {
        List<HubCallerContext> expired = [];
        bool active;
        lock (_gate)
        {
            active = TryGetLiveSession(sessionId, out var session);
            ticket = session?.Ticket;
            if (!active)
            {
                RemoveSession(sessionId, expired);
            }
        }

        Abort(expired);
        return active;
    }

    private bool TryGetLiveSession(string sessionId, [NotNullWhen(true)] out Session? session) =>
        _sessions.TryGetValue(sessionId, out session) && session.ExpiresAt > time.GetUtcNow();

    private void RemoveSession(string sessionId, List<HubCallerContext> connections)
    {
        if (_sessions.Remove(sessionId, out var session))
        {
            connections.AddRange(session.Connections.Values);
        }

        foreach (var circuitId in _circuits.Where(pair => pair.Value.SessionId == sessionId).Select(pair => pair.Key).ToList())
        {
            _circuits.Remove(circuitId);
        }
    }

    private void PruneSessions(List<HubCallerContext> connections)
    {
        var now = time.GetUtcNow();
        foreach (var expired in _sessions.Where(pair => pair.Value.ExpiresAt <= now).Select(pair => pair.Key).ToList())
        {
            RemoveSession(expired, connections);
        }
    }

    private void PruneCircuits()
    {
        var cutoff = time.GetUtcNow() - DetachedLifetime;
        var detached = _circuits.Where(pair => pair.Value.DetachedAt is not null)
            .OrderBy(pair => pair.Value.DetachedAt).ToList();
        var excess = detached.Count - MaxDetachedCircuits;
        foreach (var (circuitId, circuit) in detached)
        {
            if (excess-- > 0 || circuit.DetachedAt <= cutoff)
            {
                _circuits.Remove(circuitId);
            }
        }
    }

    private DateTimeOffset ExpiresAt(AuthenticationTicket ticket) =>
        ticket.Properties.ExpiresUtc ?? time.GetUtcNow() + OidcSignIn.SessionLifetime;

    private static void Stamp(AuthenticationTicket ticket, string key)
    {
        var identity = ticket.Principal.Identities.First();
        foreach (var claim in ticket.Principal.FindAll(SessionClaimType).ToList())
        {
            identity.TryRemoveClaim(claim);
        }

        identity.AddClaim(new Claim(SessionClaimType, key, ClaimValueTypes.String, CookieAuthenticationDefaults.AuthenticationScheme));
    }

    private static void Abort(List<HubCallerContext> connections)
    {
        foreach (var connection in connections)
        {
            connection.Abort();
        }
    }

    private sealed record Session(AuthenticationTicket Ticket, DateTimeOffset ExpiresAt)
    {
        public Dictionary<string, HubCallerContext> Connections { get; } = new(StringComparer.Ordinal);
    }

    private sealed record CircuitEntry(Guid OwnerId, string SessionId, string? ConnectionId, DateTimeOffset? DetachedAt);
}
