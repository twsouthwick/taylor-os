namespace TayOs.Components.Cards;

/// <summary>Bounded, owner-scoped image links and bytes. Registration never contacts the upstream.</summary>
internal sealed class CardImageCache(CardImageFetcher fetcher, TimeProvider clock, ILogger<CardImageCache> logger)
{
    private const int MaxEntries = 256;
    private const int MaxCachedBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan UnusedLifetime = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(8);

    private readonly Lock _gate = new();
    private readonly LinkedList<Entry> _recent = new();
    private readonly Dictionary<Guid, LinkedListNode<Entry>> _byKey = [];
    private readonly Dictionary<(Guid Owner, string Source), LinkedListNode<Entry>> _bySource = [];
    private readonly SemaphoreSlim _downloads = new(4);
    private int _cachedBytes;

    internal Guid Register(Guid owner, Uri source)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            for (var node = _recent.First; node is not null;)
            {
                var next = node.Next;
                if (node.Value.Expires <= now)
                    Remove(node);
                node = next;
            }

            if (_bySource.TryGetValue((owner, source.AbsoluteUri), out var prior))
            {
                Touch(prior);
                return prior.Value.Key;
            }

            if (_recent.Count == MaxEntries)
                Remove(_recent.First!);

            var entry = new Entry(Guid.NewGuid(), owner, source, now + UnusedLifetime);
            var added = _recent.AddLast(entry);
            _byKey.Add(entry.Key, added);
            _bySource.Add((owner, source.AbsoluteUri), added);
            return entry.Key;
        }
    }

    internal async Task<CardImageBytes?> ReadAsync(Guid owner, Guid key, CancellationToken ct)
    {
        Entry entry;
        lock (_gate)
        {
            if (Find(owner, key) is not { } node)
                return null;

            entry = node.Value;
            if (entry.Image is { } hit)
                return hit;
        }

        using var deadline = new CancellationTokenSource(RequestBudget, clock);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            await entry.FetchGate.WaitAsync(request.Token);
            try
            {
                lock (_gate)
                {
                    if (Find(owner, key) is not { } current)
                        return null;
                    if (current.Value.Image is { } reused)
                        return reused;
                }

                await _downloads.WaitAsync(request.Token);
                try
                {
                    lock (_gate)
                    {
                        if (Find(owner, key) is null)
                            return null;
                    }

                    var image = await fetcher.FetchAsync(entry.Source, request.Token);
                    request.Token.ThrowIfCancellationRequested();
                    return Publish(owner, key, image);
                }
                finally
                {
                    _downloads.Release();
                }
            }
            finally
            {
                entry.FetchGate.Release();
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            logger.LogDebug("Adaptive Card image request exceeded its time budget.");
            return null;
        }
    }

    private CardImageBytes? Publish(Guid owner, Guid key, CardImageBytes? image)
    {
        lock (_gate)
        {
            if (Find(owner, key) is not { } node)
                return null;

            if (image is null || image.Expires <= clock.GetUtcNow())
            {
                Remove(node);
                return null;
            }

            // Evict cached bytes from least-recently used images without discarding unfetched links.
            for (var oldest = _recent.First; oldest is not null && _cachedBytes + image.Bytes.Length > MaxCachedBytes;)
            {
                var next = oldest.Next;
                if (oldest.Value.Image is not null)
                    Remove(oldest);
                oldest = next;
            }

            node.Value.Image = image;
            node.Value.Expires = image.Expires;
            _cachedBytes += image.Bytes.Length;
            return image;
        }
    }

    private LinkedListNode<Entry>? Find(Guid owner, Guid key)
    {
        if (!_byKey.TryGetValue(key, out var node) || node.Value.Owner != owner)
            return null;
        if (node.Value.Expires <= clock.GetUtcNow())
        {
            Remove(node);
            return null;
        }

        Touch(node);
        return node;
    }

    private void Touch(LinkedListNode<Entry> node)
    {
        _recent.Remove(node);
        _recent.AddLast(node);
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        var entry = node.Value;
        _bySource.Remove((entry.Owner, entry.Source.AbsoluteUri));
        _byKey.Remove(entry.Key);
        _recent.Remove(node);
        _cachedBytes -= entry.Image?.Bytes.Length ?? 0;
    }

    private sealed class Entry(Guid key, Guid owner, Uri source, DateTimeOffset expires)
    {
        internal Guid Key { get; } = key;
        internal Guid Owner { get; } = owner;
        internal Uri Source { get; } = source;
        internal DateTimeOffset Expires { get; set; } = expires;
        internal CardImageBytes? Image { get; set; }
        internal SemaphoreSlim FetchGate { get; } = new(1);
    }
}
