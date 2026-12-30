using TayOs.Services.News;

namespace TayOs.Testing.Fakes;

/// <summary>One owner's added publishers, by name and then ID. Origins are unique; it doesn't enforce a limit.</summary>
public sealed class InMemoryNewsPublisherEntries : INewsPublisherEntries
{
    private readonly Lock _gate = new();
    private readonly List<NewsPublisherEntry> _entries = [];

    public Task<IReadOnlyList<NewsPublisherEntry>> ListAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult<IReadOnlyList<NewsPublisherEntry>>([.. _entries
                .OrderBy(entry => entry.Name, StringComparer.Ordinal).ThenBy(entry => entry.Id, StringComparer.Ordinal)]);
    }

    public Task<NewsPublisherChange> AddAsync(NewsPublisherEntry entry, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_entries.Any(saved => saved.Origin == entry.Origin))
                return Task.FromResult(NewsPublisherChange.DuplicateOrigin);
            _entries.Add(entry);
            return Task.FromResult(NewsPublisherChange.Saved);
        }
    }

    public Task<NewsPublisherChange> UpdateAsync(NewsPublisherEntry entry, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var index = _entries.FindIndex(saved => saved.Id == entry.Id);
            if (index < 0)
                return Task.FromResult(NewsPublisherChange.Missing);
            if (_entries.Any(saved => saved.Id != entry.Id && saved.Origin == entry.Origin))
                return Task.FromResult(NewsPublisherChange.DuplicateOrigin);
            _entries[index] = entry;
            return Task.FromResult(NewsPublisherChange.Saved);
        }
    }

    public Task<bool> RemoveAsync(string publisherId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult(_entries.RemoveAll(entry => entry.Id == publisherId) != 0);
    }
}
