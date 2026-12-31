namespace TayOs.Services;

/// <summary>The features with a platform shared-cache policy.</summary>
public enum CacheFeature
{
    MailBody = 1,
    Agenda = 2,
    Article = 3,
    JobLog = 4,
    PhotoListing = 5,
}

/// <summary>
/// Shared cache for refetchable content and short-lived diagnostics. Values are JSON serialized,
/// encrypted with Data Protection unless the scope is public, and always expire. Never cache credentials,
/// cookies, authorization headers, <c>Set-Cookie</c> values or tokens, and never use the cache instead of
/// PostgreSQL for durable state (jobs, cursors, classifications, embeddings, pending operations, tokens, keys).
/// </summary>
public interface ISharedCache
{
    /// <summary>
    /// Returns the cached value or runs <paramref name="factory"/> once for concurrent callers of the same key.
    /// An unreadable, tampered or missing entry, or an unavailable cache, falls back to the factory. If the
    /// shared factory throws, every concurrent caller gets that exception; none of them refetch.
    /// </summary>
    ValueTask<T> GetOrCreateAsync<T>(CacheFeature feature, CacheScope scope, string identifier,
        Func<CancellationToken, ValueTask<T>> factory, TimeSpan? timeToLive = null, CancellationToken ct = default);

    /// <summary>
    /// Returns the cached value without fetching it, or null on a miss. An unreadable or tampered entry, or an
    /// unavailable cache, is a miss.
    /// </summary>
    ValueTask<T?> TryGetAsync<T>(CacheFeature feature, CacheScope scope, string identifier, CancellationToken ct = default)
        where T : class;

    /// <summary>Replaces the cached value for a source that pushes fresh content.</summary>
    ValueTask SetAsync<T>(CacheFeature feature, CacheScope scope, string identifier, T value,
        TimeSpan? timeToLive = null, CancellationToken ct = default);

    ValueTask RemoveAsync(CacheFeature feature, CacheScope scope, string identifier, CancellationToken ct = default);
}
