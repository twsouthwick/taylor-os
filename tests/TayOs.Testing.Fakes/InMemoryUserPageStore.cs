using TayOs.Pages;
using TayOs.Services;

namespace TayOs.Testing.Fakes;

/// <summary>
/// Owner-keyed custom pages and page layouts for unit tests. A semaphore stands in for the owner lock, so a write's change
/// runs alone; its writes are applied together when it returns, and an exception applies none. Layouts are kept as the JSON
/// text the rules save. It models no transactions or query translation; keep PostgreSQL tests for those.
/// </summary>
public sealed class InMemoryUserPageStore : IUserPageStore
{
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Owner> _owners = [];

    /// <summary>Saves a page without running the page rules, as an earlier release or another session would have.</summary>
    public void Seed(Guid ownerId, SavedPage page)
    {
        lock (_gate)
            For(ownerId).Pages[page.Id] = page;
    }

    /// <summary>Saves layout JSON for a page ID without running the layout rules. It needn't be readable.</summary>
    public void SeedLayout(Guid ownerId, string pageId, string layout)
    {
        lock (_gate)
            For(ownerId).Layouts[pageId] = layout;
    }

    /// <summary>Records that the owner's starters were already copied in.</summary>
    public void MarkSeeded(Guid ownerId)
    {
        lock (_gate)
            For(ownerId).Seeded = true;
    }

    /// <summary>The owner's saved pages in saved order.</summary>
    public IReadOnlyList<SavedPage> Pages(Guid ownerId)
    {
        lock (_gate)
            return Ordered(For(ownerId));
    }

    /// <summary>The owner's saved layout JSON for a page ID, or null.</summary>
    public string? Layout(Guid ownerId, string pageId)
    {
        lock (_gate)
            return For(ownerId).Layouts.GetValueOrDefault(pageId);
    }

    /// <summary>Whether the owner's starters were copied in.</summary>
    public bool IsSeeded(Guid ownerId)
    {
        lock (_gate)
            return For(ownerId).Seeded;
    }

    public Task<T> ReadAsync<T>(ITayOsUser user, Func<IUserPageReader, CancellationToken, Task<T>> read, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return read(new Reader(this, user.Id), ct);
    }

    public async Task<T> WriteAsync<T>(ITayOsUser user, Func<IUserPageWriter, CancellationToken, Task<T>> change,
        CancellationToken ct)
    {
        await _writes.WaitAsync(ct);
        try
        {
            var writer = new Writer(this, user.Id);
            var result = await change(writer, ct);
            writer.Apply();
            return result;
        }
        finally
        {
            _writes.Release();
        }
    }

    private Owner For(Guid ownerId) =>
        _owners.TryGetValue(ownerId, out var owner) ? owner : _owners[ownerId] = new();

    private static SavedPage[] Ordered(Owner owner) =>
        [.. owner.Pages.Values.OrderBy(page => page.Order).ThenBy(page => page.Id, StringComparer.Ordinal)];

    private sealed class Owner
    {
        public Dictionary<string, SavedPage> Pages { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Layouts { get; } = new(StringComparer.Ordinal);
        public bool Seeded { get; set; }
    }

    private class Reader(InMemoryUserPageStore store, Guid ownerId) : IUserPageReader
    {
        protected InMemoryUserPageStore Store => store;
        protected Guid OwnerId => ownerId;

        public Task<bool> IsSeededAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(store.IsSeeded(ownerId));
        }

        public Task<IReadOnlyList<SavedPageEntry>> ListAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (store._gate)
            {
                var owner = store.For(ownerId);
                return Task.FromResult<IReadOnlyList<SavedPageEntry>>(
                    [.. Ordered(owner).Select(page => new SavedPageEntry(page, owner.Layouts.GetValueOrDefault(page.Id)))]);
            }
        }

        public async Task<SavedPageEntry?> FindAsync(string pageId, CancellationToken ct) =>
            (await ListAsync(ct)).FirstOrDefault(entry => entry.Page.Id == pageId);

        public Task<string?> ReadLayoutAsync(string pageId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(store.Layout(ownerId, pageId));
        }
    }

    private sealed class Writer(InMemoryUserPageStore store, Guid ownerId) : Reader(store, ownerId), IUserPageWriter
    {
        private readonly List<Action<Owner>> _changes = [];

        public void SavePage(SavedPage page) => _changes.Add(owner => owner.Pages[page.Id] = page);
        public void DeletePage(string pageId) => _changes.Add(owner => owner.Pages.Remove(pageId));
        public void SaveLayout(string pageId, string layout) => _changes.Add(owner => owner.Layouts[pageId] = layout);
        public void DeleteLayout(string pageId) => _changes.Add(owner => owner.Layouts.Remove(pageId));
        public void MarkSeeded() => _changes.Add(owner => owner.Seeded = true);

        public void Apply()
        {
            lock (Store._gate)
            {
                var owner = Store.For(OwnerId);
                foreach (var change in _changes)
                    change(owner);
            }
        }
    }
}
