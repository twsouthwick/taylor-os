using Microsoft.Extensions.Primitives;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Panes.Tests;

/// <summary>
/// One-shot owner change tokens that fire only when a test publishes. Like the real implementation, a topic without an
/// alias also fires for its alias-specific changes. Tracks live callbacks so tests can check that panes unsubscribe.
/// </summary>
internal sealed class FakeOwnerChanges : IOwnerChanges
{
    private readonly List<(Guid Owner, ChangeTopic Topic, Token Token)> _pending = [];

    public List<(Guid Owner, ChangeTopic Topic)> Watches { get; } = [];

    public int ActiveCallbacks => _pending.Sum(pending => pending.Token.Callbacks.Count);

    public IChangeToken Watch(Guid ownerId, ChangeTopic topic)
    {
        Watches.Add((ownerId, topic));
        var existing = _pending.FirstOrDefault(pending => pending.Owner == ownerId && pending.Topic == topic);
        if (existing.Token is not null)
        {
            return existing.Token;
        }
        var token = new Token();
        _pending.Add((ownerId, topic, token));
        return token;
    }

    public void Publish(Guid ownerId, ChangeTopic topic)
    {
        var fired = _pending.Where(pending => pending.Owner == ownerId
            && (pending.Topic == topic || topic.Alias is not null && pending.Topic == topic with { Alias = null })).ToArray();
        foreach (var pending in fired)
        {
            _pending.Remove(pending);
            pending.Token.Fire();
        }
    }

    private sealed class Token : IChangeToken
    {
        public List<(Action<object?> Callback, object? State)> Callbacks { get; } = [];

        public bool HasChanged { get; private set; }

        public bool ActiveChangeCallbacks => true;

        public IDisposable RegisterChangeCallback(Action<object?> callback, object? state)
        {
            var registration = (callback, state);
            Callbacks.Add(registration);
            return new Registration(() => Callbacks.Remove(registration));
        }

        public void Fire()
        {
            HasChanged = true;
            foreach (var (callback, state) in Callbacks.ToArray())
            {
                callback(state);
            }
        }
    }

    private sealed class Registration(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
