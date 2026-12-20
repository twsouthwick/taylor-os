using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.StackExchangeRedis;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Services;

/// <summary>
/// The closed list of features that may use the shared cache. Add a feature here, with its policy in
/// <see cref="SharedCacheFeatures"/>, rather than writing Redis keys directly.
/// </summary>
public enum CacheFeature
{
    MailBody = 1,
    Agenda = 2,
    Article = 3,
    JobLog = 4,
}

internal sealed record CacheFeaturePolicy(string Name, int FormatVersion, TimeSpan MaxTimeToLive, CacheScopeKind[] AllowedScopes);

internal static class SharedCacheFeatures
{
    // Bump a FormatVersion when the cached value's shape changes; old entries become unreachable and expire.
    private static readonly Dictionary<CacheFeature, CacheFeaturePolicy> Policies = new()
    {
        [CacheFeature.MailBody] = new("mail-body", 1, TimeSpan.FromMinutes(15), [CacheScopeKind.Connection]),
        // A few refresh intervals, so a failed refresh keeps the last good agenda (#64).
        [CacheFeature.Agenda] = new("agenda", 1, TimeSpan.FromHours(1), [CacheScopeKind.Connection]),
        // Public pages may be shared; pages fetched with credentials are owner and credential scoped (#94).
        [CacheFeature.Article] = new("article", 1, TimeSpan.FromHours(6), [CacheScopeKind.Public, CacheScopeKind.Credential]),
        [CacheFeature.JobLog] = new("job-log", 1, TimeSpan.FromHours(1), [CacheScopeKind.Owner]),
    };

    public static CacheFeaturePolicy Get(CacheFeature feature) =>
        Policies.TryGetValue(feature, out var policy) ? policy
            : throw new ArgumentOutOfRangeException(nameof(feature), feature, "Unknown cache feature.");
}

/// <summary>Builds cache keys from fixed fields. Callers never compose raw strings.</summary>
internal static class SharedCacheKeys
{
    public const string Purpose = "TaylorOS.Cache.v1";
    private const string None = "-";

    /// <summary>The global <c>tayos:{environment}:</c> prefix applied by <see cref="RedisCacheOptions.InstanceName"/>.</summary>
    public static string InstanceName(string environmentName)
    {
        var env = environmentName.Trim().ToLowerInvariant();
        return env.Length is > 0 and <= 32 && env.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')
            ? $"tayos:{env}:"
            : throw new InvalidOperationException("The cache environment name must be 1-32 ASCII letters, digits or '-'.");
    }

    /// <summary>Returns <c>v{format}:{feature}:{scope}:{ownerId}:{connectionId}:g{generation}:{sha256(identifier)}</c>.</summary>
    public static string Build(CacheFeature feature, CacheScope scope, string identifier)
    {
        var policy = SharedCacheFeatures.Get(feature);
        ArgumentNullException.ThrowIfNull(identifier);
        if (scope.Kind == CacheScopeKind.None)
        {
            throw new ArgumentException("Every cache key requires a scope.", nameof(scope));
        }
        if (!policy.AllowedScopes.Contains(scope.Kind))
        {
            throw new ArgumentException($"The {policy.Name} cache does not allow the {scope.Kind} scope.", nameof(scope));
        }

        var owner = scope.Kind == CacheScopeKind.Public ? None : scope.OwnerId.ToString("N");
        return string.Join(':',
            "v" + policy.FormatVersion.ToString(CultureInfo.InvariantCulture),
            policy.Name,
            scope.Kind.ToString().ToLowerInvariant(),
            owner,
            scope.PartitionId ?? None,
            "g" + scope.Generation.ToString(CultureInfo.InvariantCulture),
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identifier))));
    }

    public static IDataProtector? CreateProtector(IDataProtectionProvider provider, CacheFeature feature, CacheScope scope) =>
        scope.Kind == CacheScopeKind.Public
            ? null
            : provider.CreateProtector(Purpose, SharedCacheFeatures.Get(feature).Name, scope.OwnerId.ToString("N"), scope.PartitionId ?? None);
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

    /// <summary>Replaces the cached value, for a source that pushes fresh content (for example a background refresh).</summary>
    ValueTask SetAsync<T>(CacheFeature feature, CacheScope scope, string identifier, T value,
        TimeSpan? timeToLive = null, CancellationToken ct = default);

    ValueTask RemoveAsync(CacheFeature feature, CacheScope scope, string identifier, CancellationToken ct = default);
}

internal sealed partial class SharedCache(HybridCache cache, IDataProtectionProvider protection, ILogger<SharedCache> logger,
    IDistributedCache? distributedCache = null) : ISharedCache
{
    public async ValueTask<T> GetOrCreateAsync<T>(CacheFeature feature, CacheScope scope, string identifier,
        Func<CancellationToken, ValueTask<T>> factory, TimeSpan? timeToLive = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var key = SharedCacheKeys.Build(feature, scope, identifier);
        var policy = SharedCacheFeatures.Get(feature);
        var options = EntryOptions(policy, timeToLive);
        var protector = SharedCacheKeys.CreateProtector(protection, feature, scope);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            // A failed shared fetch propagates to every waiting caller; refetching would multiply a throttled
            // or rejected request. Redis failures never reach here: FailOpenDistributedCache absorbs them.
            var fetch = new Fetch<T>(factory, protector);
            var payload = await cache.GetOrCreateAsync(key, fetch, static (f, token) => f.RunAsync(token), options, cancellationToken: ct);

            if (fetch.Produced)
            {
                return fetch.Value!;
            }
            if (TryRead(payload, protector, out T value))
            {
                return value;
            }

            // A purpose-chain mismatch, tampering or an old shape: treat as a miss and replace the entry.
            LogUnreadableEntry(logger, policy.Name);
            await RemoveQuietlyAsync(key, policy.Name, ct);
        }

        return await factory(ct);
    }

    public async ValueTask<T?> TryGetAsync<T>(CacheFeature feature, CacheScope scope, string identifier, CancellationToken ct = default)
        where T : class
    {
        var key = SharedCacheKeys.Build(feature, scope, identifier);
        var policy = SharedCacheFeatures.Get(feature);
        var payload = await cache.GetOrCreateAsync(key, static _ => ValueTask.FromResult<byte[]>(null!),
            feature == CacheFeature.JobLog && distributedCache is not null ? DistributedReadOnly : ReadOnly, cancellationToken: ct);
        if (payload is null)
        {
            return null;
        }
        if (TryRead(payload, SharedCacheKeys.CreateProtector(protection, feature, scope), out T value))
        {
            return value;
        }
        LogUnreadableEntry(logger, policy.Name);
        await RemoveQuietlyAsync(key, policy.Name, ct);
        return null;
    }

    public async ValueTask SetAsync<T>(CacheFeature feature, CacheScope scope, string identifier, T value,
        TimeSpan? timeToLive = null, CancellationToken ct = default)
    {
        var key = SharedCacheKeys.Build(feature, scope, identifier);
        var policy = SharedCacheFeatures.Get(feature);
        var options = EntryOptions(policy, timeToLive);
        var json = JsonSerializer.SerializeToUtf8Bytes(value);
        var protector = SharedCacheKeys.CreateProtector(protection, feature, scope);
        await cache.SetAsync(key, protector is null ? json : protector.Protect(json), options, cancellationToken: ct);
    }

    public async ValueTask RemoveAsync(CacheFeature feature, CacheScope scope, string identifier, CancellationToken ct = default) =>
        await RemoveQuietlyAsync(SharedCacheKeys.Build(feature, scope, identifier), SharedCacheFeatures.Get(feature).Name, ct);

    // Reads L1 then L2 without calling a factory or storing the miss.
    private static readonly HybridCacheEntryOptions ReadOnly = new()
    {
        Flags = HybridCacheEntryFlags.DisableUnderlyingData | HybridCacheEntryFlags.DisableLocalCacheWrite
            | HybridCacheEntryFlags.DisableDistributedCacheWrite,
    };

    // Live logs can change on another replica between reads.
    private static readonly HybridCacheEntryOptions DistributedReadOnly = new()
    {
        Flags = ReadOnly.Flags | HybridCacheEntryFlags.DisableLocalCacheRead
    };

    private static HybridCacheEntryOptions EntryOptions(CacheFeaturePolicy policy, TimeSpan? timeToLive)
    {
        var ttl = timeToLive ?? policy.MaxTimeToLive;
        if (ttl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeToLive), "Cache entries require a positive time to live.");
        }
        var capped = ttl < policy.MaxTimeToLive ? ttl : policy.MaxTimeToLive;
        return new HybridCacheEntryOptions { Expiration = capped, LocalCacheExpiration = capped };
    }

    private async ValueTask RemoveQuietlyAsync(string key, string feature, CancellationToken ct)
    {
        try
        {
            await cache.RemoveAsync(key, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogCacheUnavailable(logger, feature, ex.GetType().Name);
        }
    }

    private static bool TryRead<T>(byte[] payload, IDataProtector? protector, out T value)
    {
        try
        {
            var json = protector is null ? payload : protector.Unprotect(payload);
            value = JsonSerializer.Deserialize<T>(json)!;
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or NotSupportedException)
        {
            value = default!;
            return false;
        }
    }

    private sealed class Fetch<T>(Func<CancellationToken, ValueTask<T>> factory, IDataProtector? protector)
    {
        public bool Produced { get; private set; }
        public T? Value { get; private set; }

        public async ValueTask<byte[]> RunAsync(CancellationToken ct)
        {
            Value = await factory(ct);
            Produced = true;
            var json = JsonSerializer.SerializeToUtf8Bytes(Value);
            return protector is null ? json : protector.Protect(json);
        }
    }

    [LoggerMessage(EventId = 9901, Level = LogLevel.Warning,
        Message = "The shared cache is unavailable for {Feature} ({ExceptionType}); fetching from the source.")]
    private static partial void LogCacheUnavailable(ILogger logger, string feature, string exceptionType);

    [LoggerMessage(EventId = 9902, Level = LogLevel.Information,
        Message = "A {Feature} cache entry could not be read and was treated as a miss.")]
    private static partial void LogUnreadableEntry(ILogger logger, string feature);
}

/// <summary>
/// Makes the distributed (Redis) layer optional: failures are logged and treated as misses or skipped writes,
/// so features fetch from the source again and stay correct. After a failure the layer is bypassed for a short
/// window, so an outage doesn't add a connection timeout to every request or log every call.
/// </summary>
internal sealed partial class FailOpenDistributedCache(IDistributedCache inner, ILogger<FailOpenDistributedCache> logger,
    TimeProvider timeProvider) : IDistributedCache
{
    internal static readonly TimeSpan BypassWindow = TimeSpan.FromSeconds(30);

    private sealed record BypassState(long StartedAt);
    private BypassState? _bypass;

    public byte[]? Get(string key) => Try(() => inner.Get(key), null);

    public async Task<byte[]?> GetAsync(string key, CancellationToken token = default) =>
        await TryAsync(async () => await inner.GetAsync(key, token), null, token);

    public void Refresh(string key) => Try(() => { inner.Refresh(key); return true; }, false);

    public async Task RefreshAsync(string key, CancellationToken token = default) =>
        await TryAsync(async () => { await inner.RefreshAsync(key, token); return true; }, false, token);

    public void Remove(string key) => Try(() => { inner.Remove(key); return true; }, false);

    public async Task RemoveAsync(string key, CancellationToken token = default) =>
        await TryAsync(async () => { await inner.RemoveAsync(key, token); return true; }, false, token);

    public void Set(string key, byte[] value, DistributedCacheEntryOptions options) =>
        Try(() => { inner.Set(key, value, options); return true; }, false);

    public async Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) =>
        await TryAsync(async () => { await inner.SetAsync(key, value, options, token); return true; }, false, token);

    private T Try<T>(Func<T> action, T fallback)
    {
        if (Bypassed)
        {
            return fallback;
        }
        try
        {
            return action();
        }
        catch (Exception ex)
        {
            Fail(ex);
            return fallback;
        }
    }

    private async Task<T> TryAsync<T>(Func<Task<T>> action, T fallback, CancellationToken token)
    {
        if (Bypassed)
        {
            return fallback;
        }
        try
        {
            return await action();
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
        {
            Fail(ex);
            return fallback;
        }
    }

    private bool Bypassed => Volatile.Read(ref _bypass) is { } bypass
        && timeProvider.GetElapsedTime(bypass.StartedAt) < BypassWindow;

    private void Fail(Exception ex)
    {
        Volatile.Write(ref _bypass, new BypassState(timeProvider.GetTimestamp()));
        LogUnavailable(logger, ex.GetType().Name, (int)BypassWindow.TotalSeconds);
    }

    [LoggerMessage(EventId = 9900, Level = LogLevel.Warning,
        Message = "The distributed cache is unavailable ({ExceptionType}); treating requests as cache misses for {Seconds} seconds.")]
    private static partial void LogUnavailable(ILogger logger, string exceptionType, int seconds);
}

internal static class SharedCacheRegistration
{
    public const string ConnectionName = "cache";

    extension(IHostApplicationBuilder builder)
    {
        /// <summary>
        /// Registers <see cref="HybridCache"/> and <see cref="ISharedCache"/>. When Aspire supplies the <c>cache</c>
        /// connection, Redis is the distributed layer with the <c>tayos:{environment}:</c> prefix; otherwise the cache
        /// is in-process only, which is logged when the app starts.
        /// </summary>
        public IHostApplicationBuilder AddSharedCache()
        {
            if (builder.Services.Any(d => d.ServiceType == typeof(ISharedCache)))
            {
                return builder;
            }

            if (!string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString(ConnectionName)))
            {
                var instanceName = SharedCacheKeys.InstanceName(builder.Environment.EnvironmentName);
                builder.AddRedisDistributedCache(ConnectionName, settings =>
                {
                    settings.DisableHealthChecks = true; // The cache fails open and is not a readiness dependency.
                    settings.DisableTracing = true;
                });
                builder.Services.Configure<RedisCacheOptions>(options => options.InstanceName = instanceName);
                builder.Services.DecorateDistributedCacheFailOpen();
            }
            else
            {
                builder.Services.AddSingleton<IStartupFilter, InProcessCacheNotice>();
            }

            builder.Services.AddHybridCache();
            builder.Services.TryAddSingleton<ISharedCache, SharedCache>();
            return builder;
        }
    }

    public static void DecorateDistributedCacheFailOpen(this IServiceCollection services)
    {
        var descriptor = services.LastOrDefault(d => d.ServiceType == typeof(IDistributedCache) && !d.IsKeyedService)
            ?? throw new InvalidOperationException("No distributed cache is registered.");
        services.Remove(descriptor);
        services.AddSingleton<IDistributedCache>(sp => new FailOpenDistributedCache(
            descriptor.ImplementationInstance as IDistributedCache
                ?? descriptor.ImplementationFactory?.Invoke(sp) as IDistributedCache
                ?? (IDistributedCache)ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType!),
            sp.GetRequiredService<ILogger<FailOpenDistributedCache>>(),
            sp.GetRequiredService<TimeProvider>()));
    }

    private sealed class InProcessCacheNotice(ILoggerFactory loggers) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            loggers.CreateLogger(typeof(SharedCache).Assembly.GetName().Name!)
                .LogInformation("No \"cache\" connection is configured; the shared cache is in-process only.");
            next(app);
        };
    }
}
