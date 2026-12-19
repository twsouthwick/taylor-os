using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using TayOs.Services;
using TayOs.Tests.Fakes;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class SharedCacheTests
{
    private static readonly Guid Alice = Guid.Parse("a11ce000-0000-0000-0000-000000000001");
    private static readonly Guid Bob = Guid.Parse("b0b00000-0000-0000-0000-000000000002");

    [Fact]
    public void AKeyWithoutAScopeOrWithADisallowedScopeIsRejected()
    {
        Assert.Throws<ArgumentException>(() => SharedCacheKeys.Build(CacheFeature.MailBody, default, "message-1"));
        Assert.Throws<ArgumentException>(() => SharedCacheKeys.Build(CacheFeature.Agenda, CacheScope.Public, "week"));
        Assert.Throws<ArgumentException>(() => SharedCacheKeys.Build(CacheFeature.Article, CacheScope.Owner(Alice), "https://example.test/"));
        Assert.Throws<ArgumentException>(() => CacheScope.Owner(Guid.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(() => SharedCacheKeys.Build((CacheFeature)99, CacheScope.Public, "x"));
    }

    [Fact]
    public void IdentifiersAreHashedAndSeparatorsCannotBeInjected()
    {
        var scope = CacheScope.Connection(Alice, "conn1", 4);
        var key = SharedCacheKeys.Build(CacheFeature.MailBody, scope, "alice@example.test:inbox:message-1");

        Assert.Equal($"v1:mail-body:connection:{Alice:N}:conn1:g4:", key[..(key.LastIndexOf(':') + 1)]);
        Assert.Equal(64, key[(key.LastIndexOf(':') + 1)..].Length);
        Assert.Equal(6, key.Count(c => c == ':'));
        Assert.DoesNotContain("alice", key);
        Assert.DoesNotContain("inbox", key);
        Assert.NotEqual(SharedCacheKeys.Build(CacheFeature.MailBody, scope, "a:b"), SharedCacheKeys.Build(CacheFeature.MailBody, scope, "a"));

        Assert.Throws<ArgumentException>(() => CacheScope.Connection(Alice, "conn1:g0", 0));
        Assert.Throws<ArgumentException>(() => CacheScope.Credential(Alice, "", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => CacheScope.Connection(Alice, "conn1", -1));
        Assert.Throws<InvalidOperationException>(() => SharedCacheKeys.InstanceName("prod:other"));
    }

    [Fact]
    public void KeysAreUniqueAcrossFeaturesEnvironmentsOwnersConnectionsAndGenerations()
    {
        var keys = new[]
        {
            SharedCacheKeys.Build(CacheFeature.MailBody, CacheScope.Connection(Alice, "conn1", 0), "id"),
            SharedCacheKeys.Build(CacheFeature.Agenda, CacheScope.Connection(Alice, "conn1", 0), "id"),
            SharedCacheKeys.Build(CacheFeature.MailBody, CacheScope.Connection(Bob, "conn1", 0), "id"),
            SharedCacheKeys.Build(CacheFeature.MailBody, CacheScope.Connection(Alice, "conn2", 0), "id"),
            SharedCacheKeys.Build(CacheFeature.MailBody, CacheScope.Connection(Alice, "conn1", 1), "id"),
            SharedCacheKeys.Build(CacheFeature.Article, CacheScope.Public, "id"),
            SharedCacheKeys.Build(CacheFeature.Article, CacheScope.Credential(Alice, "conn1", 0), "id"),
        };
        Assert.Equal(keys.Length, keys.Distinct().Count());

        var development = SharedCacheKeys.InstanceName("Development");
        Assert.Equal("tayos:development:", development);
        Assert.NotEqual(development + keys[0], SharedCacheKeys.InstanceName("Production") + keys[0]);
    }

    [Fact]
    public async Task OneOwnerCannotReadAnotherOwnersEntries()
    {
        using var cache = new CacheHarness();
        var alice = CacheScope.Connection(Alice, "conn1", 0);
        var bob = CacheScope.Connection(Bob, "conn1", 0);

        Assert.Equal("alice body", await cache.Shared().GetOrCreateAsync(CacheFeature.MailBody, alice, "m1", _ => ValueTask.FromResult("alice body")));
        Assert.Equal("bob body", await cache.Shared().GetOrCreateAsync(CacheFeature.MailBody, bob, "m1", _ => ValueTask.FromResult("bob body")));
        Assert.Equal("alice body", await cache.Shared().GetOrCreateAsync(CacheFeature.MailBody, alice, "m1", Unexpected<string>));

        // Private values are encrypted before reaching the distributed store.
        Assert.All(cache.Distributed.Entries.Values, e => Assert.DoesNotContain(" body", Encoding.UTF8.GetString(e.Value)));
    }

    public static TheoryData<CacheFeature, CacheScope, CacheFeature, CacheScope> MismatchedPurposes => new()
    {
        { CacheFeature.MailBody, CacheScope.Connection(Alice, "conn1", 0), CacheFeature.MailBody, CacheScope.Connection(Bob, "conn1", 0) },
        { CacheFeature.MailBody, CacheScope.Connection(Alice, "conn1", 0), CacheFeature.Agenda, CacheScope.Connection(Alice, "conn1", 0) },
        { CacheFeature.MailBody, CacheScope.Connection(Alice, "conn1", 0), CacheFeature.MailBody, CacheScope.Connection(Alice, "conn2", 0) },
    };

    [Theory]
    [MemberData(nameof(MismatchedPurposes))]
    public async Task AValueProtectedForAnotherPurposeIsACacheMiss(
        CacheFeature writtenFeature, CacheScope writtenScope, CacheFeature readFeature, CacheScope readScope)
    {
        using var cache = new CacheHarness();
        var foreign = SharedCacheKeys.CreateProtector(cache.Protection, writtenFeature, writtenScope)!
            .Protect(JsonSerializer.SerializeToUtf8Bytes("someone else's content"));
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(
            () => SharedCacheKeys.CreateProtector(cache.Protection, readFeature, readScope)!.Unprotect(foreign));

        // Plant the foreign ciphertext under the reader's key, as a key collision or a copied Redis value would.
        await cache.Hybrid().SetAsync(SharedCacheKeys.Build(readFeature, readScope, "id"), foreign);
        var calls = 0;
        var value = await cache.Shared().GetOrCreateAsync(readFeature, readScope, "id", _ => { calls++; return ValueTask.FromResult("fresh"); });

        Assert.Equal("fresh", value);
        Assert.Equal(1, calls);
        Assert.Contains(cache.Logs, l => l.Contains("treated as a miss"));
        Assert.Equal("fresh", await cache.Shared().GetOrCreateAsync(readFeature, readScope, "id", Unexpected<string>));
    }

    [Fact]
    public async Task TamperedValuesFailClosed()
    {
        using var cache = new CacheHarness();
        var scope = CacheScope.Connection(Alice, "conn1", 0);
        var key = SharedCacheKeys.Build(CacheFeature.Agenda, scope, "week");
        await cache.Shared().GetOrCreateAsync(CacheFeature.Agenda, scope, "week", _ => ValueTask.FromResult("original"));

        // Flip a ciphertext byte, keeping a well-formed cache entry.
        var ciphertext = SharedCacheKeys.CreateProtector(cache.Protection, CacheFeature.Agenda, scope)!
            .Protect(JsonSerializer.SerializeToUtf8Bytes("original"));
        ciphertext[^1] ^= 0xFF;
        await cache.Hybrid().SetAsync(key, ciphertext);
        Assert.Equal("fresh", await cache.Shared().GetOrCreateAsync(CacheFeature.Agenda, scope, "week", _ => ValueTask.FromResult("fresh")));

        // Corrupt the raw distributed bytes too; whichever layer rejects them, the value is fetched again.
        foreach (var (entryKey, entry) in cache.Distributed.Entries)
        {
            var bytes = entry.Value.ToArray();
            bytes[^1] ^= 0xFF;
            cache.Distributed.Entries[entryKey] = (bytes, entry.Options);
        }
        Assert.Equal("refetched", await cache.Shared().GetOrCreateAsync(CacheFeature.Agenda, scope, "week", _ => ValueTask.FromResult("refetched")));
    }

    [Fact]
    public async Task ConcurrentFetchesOfTheSameKeyRunTheFactoryOnce()
    {
        using var cache = new CacheHarness();
        var shared = cache.Shared();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        async ValueTask<string> Fetch(CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            await release.Task.WaitAsync(ct);
            return "agenda";
        }

        var scope = CacheScope.Connection(Alice, "conn1", 0);
        // Issue every request before allowing the factory to complete.
        var fetches = Enumerable.Range(0, 10)
            .Select(_ => shared.GetOrCreateAsync(CacheFeature.Agenda, scope, "week", Fetch).AsTask()).ToArray();
        release.SetResult();

        Assert.All(await Task.WhenAll(fetches), value => Assert.Equal("agenda", value));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task AFailedSharedFetchReachesEveryCallerWithoutRefetching()
    {
        using var cache = new CacheHarness();
        var shared = cache.Shared();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        async ValueTask<string> Fetch(CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            await release.Task.WaitAsync(ct);
            throw new HttpRequestException("Throttled", null, System.Net.HttpStatusCode.TooManyRequests);
        }

        var scope = CacheScope.Connection(Alice, "conn1", 0);
        var fetches = Enumerable.Range(0, 10)
            .Select(_ => shared.GetOrCreateAsync(CacheFeature.Agenda, scope, "week", Fetch).AsTask()).ToArray();
        release.SetResult();

        foreach (var fetch in fetches)
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => fetch);
        }
        Assert.Equal(1, calls);
        Assert.Empty(cache.Distributed.Entries);
    }

    [Fact]
    public async Task EveryEntryHasATimeToLiveCappedByItsFeature()
    {
        using var cache = new CacheHarness();
        var scope = CacheScope.Connection(Alice, "conn1", 0);
        await cache.Shared().GetOrCreateAsync(CacheFeature.MailBody, scope, "m1", _ => ValueTask.FromResult("a"), TimeSpan.FromDays(7));
        await cache.Shared().GetOrCreateAsync(CacheFeature.MailBody, scope, "m2", _ => ValueTask.FromResult("b"), TimeSpan.FromMinutes(1));

        Assert.Equal(2, cache.Distributed.Entries.Count);
        Assert.Equal(TimeSpan.FromMinutes(15),
            cache.Distributed.Entries[SharedCacheKeys.Build(CacheFeature.MailBody, scope, "m1")].Options.AbsoluteExpirationRelativeToNow);
        Assert.Equal(TimeSpan.FromMinutes(1),
            cache.Distributed.Entries[SharedCacheKeys.Build(CacheFeature.MailBody, scope, "m2")].Options.AbsoluteExpirationRelativeToNow);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await cache.Shared().GetOrCreateAsync(CacheFeature.MailBody, scope, "m3", _ => ValueTask.FromResult("c"), TimeSpan.Zero));
    }

    [Fact]
    public async Task PublicEntriesAreSharedAcrossOwnersWithoutEncryption()
    {
        using var cache = new CacheHarness();
        await cache.Shared().GetOrCreateAsync(CacheFeature.Article, CacheScope.Public, "https://example.test/a", _ => ValueTask.FromResult("public page"));

        Assert.Equal("public page", await cache.Shared().GetOrCreateAsync(CacheFeature.Article, CacheScope.Public, "https://example.test/a", Unexpected<string>));
        Assert.Contains(cache.Distributed.Entries.Values, e => Encoding.UTF8.GetString(e.Value).Contains("public page"));
    }

    [Fact]
    public async Task AnUnavailableDistributedCacheFailsOpenUntilTheBypassExpires()
    {
        using var cache = new CacheHarness(failOpen: true);
        cache.Distributed.Unavailable = true;
        var scope = CacheScope.Connection(Alice, "conn1", 0);

        var shared = cache.Shared();
        Assert.Equal("from source", await shared.GetOrCreateAsync(CacheFeature.MailBody, scope, "m1", _ => ValueTask.FromResult("from source")));
        Assert.Single(cache.Logs, l => l.Contains("distributed cache is unavailable"));

        var tick = TimeSpan.FromTicks(1);
        cache.Time.Advance(FailOpenDistributedCache.BypassWindow - tick);
        cache.Distributed.Unavailable = false;
        var calls = cache.Distributed.Calls;
        Assert.Equal("still source", await shared.GetOrCreateAsync(CacheFeature.MailBody, scope, "m2", _ => ValueTask.FromResult("still source")));
        Assert.Equal(calls, cache.Distributed.Calls);
        Assert.Single(cache.Logs, l => l.Contains("distributed cache is unavailable"));

        cache.Time.Advance(tick);
        Assert.Equal("cached again", await shared.GetOrCreateAsync(CacheFeature.MailBody, scope, "m3", _ => ValueTask.FromResult("cached again")));
        Assert.Single(cache.Distributed.Entries);
        await shared.RemoveAsync(CacheFeature.MailBody, scope, "m3");
        Assert.Empty(cache.Distributed.Entries);
    }

    [Fact]
    public async Task TryGetReadsPushedValuesWithoutStoringMisses()
    {
        using var cache = new CacheHarness();
        var scope = CacheScope.Connection(Alice, "conn1", 0);

        Assert.Null(await cache.Shared().TryGetAsync<string>(CacheFeature.Agenda, scope, "week"));
        Assert.Empty(cache.Distributed.Entries);

        await cache.Shared().SetAsync(CacheFeature.Agenda, scope, "week", "private agenda", TimeSpan.FromDays(1));
        var entry = Assert.Single(cache.Distributed.Entries.Values);
        Assert.DoesNotContain("private", Encoding.UTF8.GetString(entry.Value));
        Assert.Equal(TimeSpan.FromHours(1), entry.Options.AbsoluteExpirationRelativeToNow);

        // A new process reads it from the distributed layer; other owners and generations miss.
        Assert.Equal("private agenda", await cache.Shared().TryGetAsync<string>(CacheFeature.Agenda, scope, "week"));
        Assert.Null(await cache.Shared().TryGetAsync<string>(CacheFeature.Agenda, CacheScope.Connection(Bob, "conn1", 0), "week"));
        Assert.Null(await cache.Shared().TryGetAsync<string>(CacheFeature.Agenda, CacheScope.Connection(Alice, "conn1", 1), "week"));

        var ciphertext = entry.Value.ToArray();
        ciphertext[^1] ^= 0xFF;
        await cache.Hybrid().SetAsync(SharedCacheKeys.Build(CacheFeature.Agenda, scope, "week"), ciphertext);
        Assert.Null(await cache.Shared().TryGetAsync<string>(CacheFeature.Agenda, scope, "week"));
        Assert.Contains(cache.Logs, l => l.Contains("treated as a miss"));
    }

    private static ValueTask<T> Unexpected<T>(CancellationToken ct) => throw new InvalidOperationException("The cached value should have been used.");

    /// <summary>
    /// Each <see cref="Shared"/> call starts a new process-like container (empty L1) over the same distributed
    /// store and Data Protection keys, so reads go through the distributed layer.
    /// </summary>
    private sealed class CacheHarness(bool failOpen = false) : IDisposable
    {
        private readonly List<ServiceProvider> providers = [];
        public InMemoryDistributedCache Distributed { get; } = new();
        public FakeTimeProvider Time { get; } = new();
        public IDataProtectionProvider Protection { get; } = new EphemeralDataProtectionProvider();
        public ConcurrentQueue<string> Logs { get; } = new();
        private ServiceProvider? current;

        public ISharedCache Shared() => (current = Build()).GetRequiredService<ISharedCache>();

        public HybridCache Hybrid() => (current ??= Build()).GetRequiredService<HybridCache>();

        private ServiceProvider Build()
        {
            var services = new ServiceCollection();
            services.AddLogging(logging => logging.AddProvider(new ListLoggerProvider(Logs)));
            services.AddSingleton<IDistributedCache>(Distributed);
            if (failOpen)
            {
                services.AddSingleton<TimeProvider>(Time);
                services.DecorateDistributedCacheFailOpen();
            }
            services.AddSingleton(Protection);
            services.AddHybridCache();
            services.AddSingleton<ISharedCache, SharedCache>();
            var provider = services.BuildServiceProvider();
            providers.Add(provider);
            return provider;
        }

        public void Dispose() => providers.ForEach(p => p.Dispose());
    }

    private sealed class ListLoggerProvider(ConcurrentQueue<string> logs) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new ListLogger(logs);
        public void Dispose() { }

        private sealed class ListLogger(ConcurrentQueue<string> logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                logs.Enqueue(formatter(state, exception));
        }
    }
}
