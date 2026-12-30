using Microsoft.Extensions.Primitives;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Testing.Fakes;

public sealed class InMemoryOwnerChanges : IOwnerChangePublisher, IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(Guid Owner, ChangeTopic Topic), CancellationTokenSource> _watches = [];
    private readonly List<(Guid Owner, ChangeTopic Topic)> _published = [];
    private bool _disposed;

    public IReadOnlyList<(Guid Owner, ChangeTopic Topic)> Published
    {
        get
        {
            lock (_gate)
                return _published.ToArray();
        }
    }

    public IUserChanges ForOwner(Guid owner) => new OwnerChanges(this, owner);

    public void Publish(Guid ownerId, ChangeTopic topic) => Notify(ownerId, topic, published: true);

    /// <summary>Expires the watches without recording a write, as a poll deadline would.</summary>
    public void Expire(Guid ownerId, ChangeTopic topic) => Notify(ownerId, topic, published: false);

    private void Notify(Guid owner, ChangeTopic topic, bool published)
    {
        CancellationTokenSource? exact;
        CancellationTokenSource? broad = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (published)
                _published.Add((owner, topic));
            _watches.Remove((owner, topic), out exact);
            if (published && topic.Alias is not null)
                _watches.Remove((owner, topic with { Alias = null }), out broad);
        }

        using (exact)
        using (broad)
        {
            try
            {
                exact?.Cancel();
            }
            finally
            {
                broad?.Cancel();
            }
        }
    }

    private IChangeToken Watch(Guid owner, ChangeTopic topic)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var key = (owner, topic);
            if (!_watches.TryGetValue(key, out var source))
                _watches.Add(key, source = new());
            return new CancellationChangeToken(source.Token);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var source in _watches.Values)
                source.Dispose();
            _watches.Clear();
        }
    }

    private sealed class OwnerChanges(InMemoryOwnerChanges feed, Guid owner) : IUserChanges
    {
        public IChangeToken Watch(ChangeTopic topic) => feed.Watch(owner, topic);
    }
}
