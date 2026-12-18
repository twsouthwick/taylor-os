namespace TayOs.Services.News;

internal sealed class NewsFetchCancellation
{
    private readonly HashSet<Fetch> _active = [];

    internal Fetch Track(Guid owner, Guid subscription, CancellationToken ct)
    {
        var fetch = new Fetch(this, owner, subscription, ct);
        lock (_active)
        {
            _active.Add(fetch);
        }
        return fetch;
    }

    internal void Cancel(Guid owner, Guid subscription)
    {
        lock (_active)
        {
            foreach (var fetch in _active.Where(fetch => fetch.Owner == owner && fetch.Subscription == subscription).ToArray())
            {
                fetch.Source.Cancel();
            }
        }
    }

    internal void CancelOwner(Guid owner)
    {
        lock (_active)
        {
            foreach (var fetch in _active.Where(fetch => fetch.Owner == owner).ToArray())
            {
                fetch.Source.Cancel();
            }
        }
    }

    internal sealed class Fetch(NewsFetchCancellation parent, Guid owner, Guid subscription, CancellationToken ct) : IDisposable
    {
        internal Guid Owner => owner;
        internal Guid Subscription => subscription;
        internal CancellationTokenSource Source { get; } = CancellationTokenSource.CreateLinkedTokenSource(ct);

        public void Dispose()
        {
            lock (parent._active)
            {
                parent._active.Remove(this);
                Source.Dispose();
            }
        }
    }
}
