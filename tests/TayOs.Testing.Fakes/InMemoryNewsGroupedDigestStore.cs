using TayOs.Models;
using TayOs.Services.News;

namespace TayOs.Testing.Fakes;

/// <summary>
/// One owner's grouped-digest inputs. <see cref="ReadInputsAsync"/> returns <see cref="Articles"/> covered within the
/// window, newest first and up to the limit, and records each read. It doesn't know which feed an article came from,
/// so it ignores excluded feeds; it never sees private, paused or signed-in text, which the caller leaves out of
/// <see cref="Articles"/>. Keep PostgreSQL tests for eligibility, URL dedupe and excerpt-only selection.
/// </summary>
public sealed class InMemoryNewsGroupedDigestStore : INewsGroupedDigestStore
{
    private readonly Lock _gate = new();
    private readonly List<(DateTimeOffset Start, DateTimeOffset End, string[] ExcludedFeeds, int Limit)> _reads = [];
    private IReadOnlyList<NewsDigestCandidate> _articles = [];

    /// <summary>The owner's eligible saved articles.</summary>
    public IReadOnlyList<NewsDigestCandidate> Articles
    {
        get
        {
            lock (_gate)
                return _articles;
        }
        set
        {
            lock (_gate)
                _articles = value;
        }
    }

    /// <summary>The latest saved digest that <see cref="ReadLatestAsync"/> returns.</summary>
    public NewsGroupedDigest? Latest { get; set; }

    /// <summary>Runs after each read is recorded, with the read count, before the articles are returned.</summary>
    public Action<int>? OnRead { get; set; }

    public IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End, string[] ExcludedFeeds, int Limit)> Reads
    {
        get
        {
            lock (_gate)
                return _reads.ToArray();
        }
    }

    public Task<IReadOnlyList<NewsDigestCandidate>> ReadInputsAsync(DateTimeOffset start, DateTimeOffset end,
        string[] excludedFeeds, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        int count;
        lock (_gate)
        {
            _reads.Add((start, end, excludedFeeds, limit));
            count = _reads.Count;
        }
        OnRead?.Invoke(count);
        return Task.FromResult<IReadOnlyList<NewsDigestCandidate>>([.. Articles
            .Where(article => article.CoverageUtc >= start && article.CoverageUtc <= end)
            .OrderByDescending(article => article.CoverageUtc)
            .Take(limit)]);
    }

    public Task<NewsGroupedDigest?> ReadLatestAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Latest);
    }
}
