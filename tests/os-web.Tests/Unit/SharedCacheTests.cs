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

    public static TheoryData<CacheFeature, CacheScope> DisallowedScopes => new()
    {
        { CacheFeature.MailBody, default },
        { CacheFeature.Agenda, CacheScope.Public },
        { CacheFeature.Article, CacheScope.Owner(Alice) },
    };

    [Theory]
    [MemberData(nameof(DisallowedScopes))]
    public void AKeyWithoutAScopeOrWithADisallowedScopeIsRejected(CacheFeature feature, CacheScope scope)
    {
        // Arrange

        // Act & Assert
        Assert.Throws<ArgumentException>(() => SharedCacheKeys.Build(feature, scope, "id"));
    }

    [Fact]
    public void AnOwnerScopeWithoutAnOwnerIsRejected()
    {
        // Arrange

        // Act & Assert
        Assert.Throws<ArgumentException>(() => CacheScope.Owner(Guid.Empty));
    }

    [Fact]
    public void AnUnknownFeatureIsRejected()
    {
        // Arrange

        // Act & Assert
        Assert.Throws<ArgumentOutOfRangeException>(() => SharedCacheKeys.Build((CacheFeature)99, CacheScope.Public, "x"));
    }

    [Fact]
    public void IdentifiersAreHashedAndSeparatorsCannotBeInjected()
    {
        // Arrange
        var scope = CacheScope.Connection(Alice, "conn1", 4);

        // Act
        var key = SharedCacheKeys.Build(CacheFeature.MailBody, scope, "alice@example.test:inbox:message-1");

        // Assert
        Assert.Equal($"v1:mail-body:connection:{Alice:N}:conn1:g4:", key[..(key.LastIndexOf(':') + 1)]);
        Assert.Equal(64, key[(key.LastIndexOf(':') + 1)..].Length);
        Assert.Equal(6, key.Count(c => c == ':'));
        Assert.DoesNotContain("alice", key);
        Assert.DoesNotContain("inbox", key);
    }

    [Fact]
    public void IdentifiersThatDifferOnlyBySeparatorsGetDifferentKeys()
    {
        // Arrange
        var scope = CacheScope.Connection(Alice, "conn1", 4);

        // Act
        string[] keys = [SharedCacheKeys.Build(CacheFeature.MailBody, scope, "a:b"), SharedCacheKeys.Build(CacheFeature.MailBody, scope, "a")];

        // Assert
        Assert.NotEqual(keys[0], keys[1]);
    }

    [Fact]
    public void AConnectionIdContainingASeparatorIsRejected()
    {
        // Arrange

        // Act & Assert
        Assert.Throws<ArgumentException>(() => CacheScope.Connection(Alice, "conn1:g0", 0));
    }

    [Fact]
    public void AnEmptyCredentialConnectionIdIsRejected()
    {
        // Arrange

        // Act & Assert
        Assert.Throws<ArgumentException>(() => CacheScope.Credential(Alice, "", 0));
    }

    [Fact]
    public void ANegativeGenerationIsRejected()
    {
        // Arrange

        // Act & Assert
        Assert.Throws<ArgumentOutOfRangeException>(() => CacheScope.Connection(Alice, "conn1", -1));
    }

    [Fact]
    public void AnInstanceNameContainingASeparatorIsRejected()
    {
        // Arrange

        // Act & Assert
        Assert.Throws<InvalidOperationException>(() => SharedCacheKeys.InstanceName("prod:other"));
    }

    [Fact]
    public void KeysAreUniqueAcrossFeaturesEnvironmentsOwnersConnectionsAndGenerations()
    {
        // Arrange

        // Act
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

        // Assert
        Assert.Equal(keys.Length, keys.Distinct().Count());
    }

    [Fact]
    public void InstanceNamesAreLowercasedAndSeparateEnvironments()
    {
        // Arrange
        var key = SharedCacheKeys.Build(CacheFeature.MailBody, CacheScope.Connection(Alice, "conn1", 0), "id");

        // Act
        string[] names = [SharedCacheKeys.InstanceName("Development"), SharedCacheKeys.InstanceName("Production")];

        // Assert
        Assert.Equal("tayos:development:", names[0]);
        Assert.NotEqual(names[0] + key, names[1] + key);
    }

    [Fact]
    public async Task OneOwnerCannotReadAnotherOwnersEntries()
    {
        // Arrange
        using var cache = new CacheHarness();
        var alice = CacheScope.Connection(Alice, "conn1", 0);
        var bob = CacheScope.Connection(Bob, "conn1", 0);
        var aliceWritten = await cache.Shared().GetOrCreateAsync(CacheFeature.MailBody, alice, "m1", _ => ValueTask.FromResult("alice body"));
        var bobWritten = await cache.Shared().GetOrCreateAsync(CacheFeature.MailBody, bob, "m1", _ => ValueTask.FromResult("bob body"));

        // Act
        var aliceRead = await cache.Shared().GetOrCreateAsync(CacheFeature.MailBody, alice, "m1", Unexpected<string>);

        // Assert
        Assert.Equal("alice body", aliceWritten);
        Assert.Equal("bob body", bobWritten);
        Assert.Equal("alice body", aliceRead);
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
        // Arrange
        using var cache = new CacheHarness();
        var foreign = await PlantForeignValueAsync(cache, writtenFeature, writtenScope, readFeature, readScope);
        var unprotectError = Record.Exception(
            () => SharedCacheKeys.CreateProtector(cache.Protection, readFeature, readScope)!.Unprotect(foreign));
        var calls = 0;

        // Act
        var value = await cache.Shared().GetOrCreateAsync(readFeature, readScope, "id", _ => { calls++; return ValueTask.FromResult("fresh"); });

        // Assert
        Assert.IsAssignableFrom<System.Security.Cryptography.CryptographicException>(unprotectError);
        Assert.Equal("fresh", value);
        Assert.Equal(1, calls);
        Assert.Contains(cache.Logs, l => l.Contains("treated as a miss"));
    }

    [Theory]
    [MemberData(nameof(MismatchedPurposes))]
    public async Task AFreshValueReplacesAForeignOneForLaterReads(
        CacheFeature writtenFeature, CacheScope writtenScope, CacheFeature readFeature, CacheScope readScope)
    {
        // Arrange
        using var cache = new CacheHarness();
        await PlantForeignValueAsync(cache, writtenFeature, writtenScope, readFeature, readScope);
        await cache.Shared().GetOrCreateAsync(readFeature, readScope, "id", _ => ValueTask.FromResult("fresh"));

        // Act
        var value = await cache.Shared().GetOrCreateAsync(readFeature, readScope, "id", Unexpected<string>);

        // Assert
        Assert.Equal("fresh", value);
    }

    [Fact]
    public async Task TamperedValuesFailClosed()
    {
        // Arrange
        using var cache = new CacheHarness();
        var scope = CacheScope.Connection(Alice, "conn1", 0);
        var key = SharedCacheKeys.Build(CacheFeature.Agenda, scope, "week");
        await cache.Shared().GetOrCreateAsync(CacheFeature.Agenda, scope, "week", _ => ValueTask.FromResult("original"));
        // Flip a ciphertext byte, keeping a well-formed cache entry.
        var ciphertext = SharedCacheKeys.CreateProtector(cache.Protection, CacheFeature.Agenda, scope)!
            .Protect(JsonSerializer.SerializeToUtf8Bytes("original"));
        ciphertext[^1] ^= 0xFF;
        await cache.Hybrid().SetAsync(key, ciphertext);

        // Act
        var value = await cache.Shared().GetOrCreateAsync(CacheFeature.Agenda, scope, "week", _ => ValueTask.FromResult("fresh"));

        // Assert
        Assert.Equal("fresh", value);
    }

    [Fact]
    public async Task CorruptedDistributedBytesAreFetchedAgain()
    {
        // Arrange
        using var cache = new CacheHarness();
        var scope = CacheScope.Connection(Alice, "conn1", 0);
        await cache.Shared().GetOrCreateAsync(CacheFeature.Agenda, scope, "week", _ => ValueTask.FromResult("original"));
        // Whichever layer rejects the corrupted bytes, the value is fetched again.
        foreach (var (entryKey, entry) in cache.Distributed.Entries)
        {
            var bytes = entry.Value.ToArray();
            bytes[^1] ^= 0xFF;
            cache.Distributed.Entries[entryKey] = (bytes, entry.Options);
        }

        // Act
        var value = await cache.Shared().GetOrCreateAsync(CacheFeature.Agenda, scope, "week", _ => ValueTask.FromResult("refetched"));

        // Assert
        Assert.Equal("refetched", value);
    }

    [Fact]
    public async Task ConcurrentFetchesOfTheSameKeyRunTheFactoryOnce()
    {
        // Arrange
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

        // Act
        release.SetResult();
        var values = await Task.WhenAll(fetches);

        // Assert
        Assert.All(values, value => Assert.Equal("agenda", value));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task AFailedSharedFetchReachesEveryCallerWithoutRefetching()
    {
        // Arrange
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

        // Act
        release.SetResult();
        var errors = await Task.WhenAll(fetches.Select(fetch => Record.ExceptionAsync(() => fetch)));

        // Assert
        Assert.All(errors, error => Assert.IsType<HttpRequestException>(error));
        Assert.Equal(1, calls);
        Assert.Empty(cache.Distributed.Entries);
    }

    [Fact]
    public async Task TwoEntriesKeepTheirOwnTimeToLiveCappedByTheirFeature()
    {
        // Arrange
        using var cache = new CacheHarness();
        var scope = CacheScope.Connection(Alice, "conn1", 0);
        await cache.Shared().GetOrCreateAsync(CacheFeature.MailBody, scope, "m1", _ => ValueTask.FromResult("a"),
            TimeSpan.FromDays(7));

        // Act
        await cache.Shared().GetOrCreateAsync(CacheFeature.MailBody, scope, "m2", _ => ValueTask.FromResult("b"),
            TimeSpan.FromMinutes(1));

        // Assert
        var entries = cache.Distributed.Entries;
        Assert.Equal(2, entries.Count);
        Assert.Equal(TimeSpan.FromMinutes(15),
            entries[SharedCacheKeys.Build(CacheFeature.MailBody, scope, "m1")].Options.AbsoluteExpirationRelativeToNow);
        Assert.Equal(TimeSpan.FromMinutes(1),
            entries[SharedCacheKeys.Build(CacheFeature.MailBody, scope, "m2")].Options.AbsoluteExpirationRelativeToNow);
    }

    [Fact]
    public async Task AZeroTimeToLiveIsRejected()
    {
        // Arrange
        using var cache = new CacheHarness();

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await cache.Shared().GetOrCreateAsync(CacheFeature.MailBody, CacheScope.Connection(Alice, "conn1", 0), "m3", _ => ValueTask.FromResult("c"), TimeSpan.Zero));
    }

    [Fact]
    public async Task PublicEntriesAreSharedAcrossOwnersWithoutEncryption()
    {
        // Arrange
        using var cache = new CacheHarness();
        await cache.Shared().GetOrCreateAsync(CacheFeature.Article, CacheScope.Public, "https://example.test/a", _ => ValueTask.FromResult("public page"));

        // Act
        var value = await cache.Shared().GetOrCreateAsync(CacheFeature.Article, CacheScope.Public, "https://example.test/a", Unexpected<string>);

        // Assert
        Assert.Equal("public page", value);
        Assert.Contains(cache.Distributed.Entries.Values, e => Encoding.UTF8.GetString(e.Value).Contains("public page"));
    }

    [Fact]
    public async Task AnUnavailableDistributedCacheFailsOpen()
    {
        // Arrange
        using var cache = new CacheHarness(failOpen: true);
        cache.Distributed.Unavailable = true;
        var scope = CacheScope.Connection(Alice, "conn1", 0);
        var shared = cache.Shared();

        // Act
        var value = await shared.GetOrCreateAsync(CacheFeature.MailBody, scope, "m1", _ => ValueTask.FromResult("from source"));

        // Assert
        Assert.Equal("from source", value);
        Assert.Single(cache.Logs, l => l.Contains("distributed cache is unavailable"));
    }

    [Fact]
    public async Task TheDistributedCacheStaysBypassedUntilTheWindowEnds()
    {
        // Arrange
        using var cache = new CacheHarness(failOpen: true);
        var (shared, scope) = await FailOpenAsync(cache);
        cache.Time.Advance(FailOpenDistributedCache.BypassWindow - TimeSpan.FromTicks(1));
        cache.Distributed.Unavailable = false;
        var calls = cache.Distributed.Calls;

        // Act
        var value = await shared.GetOrCreateAsync(CacheFeature.MailBody, scope, "m2", _ => ValueTask.FromResult("still source"));

        // Assert
        Assert.Equal("still source", value);
        Assert.Equal(calls, cache.Distributed.Calls);
        Assert.Single(cache.Logs, l => l.Contains("distributed cache is unavailable"));
    }

    [Fact]
    public async Task AnUnavailableDistributedCacheFailsOpenUntilTheBypassExpires()
    {
        // Arrange
        using var cache = new CacheHarness(failOpen: true);
        var (shared, scope) = await FailOpenAsync(cache);
        var tick = TimeSpan.FromTicks(1);
        cache.Time.Advance(FailOpenDistributedCache.BypassWindow - tick);
        cache.Distributed.Unavailable = false;
        // A request bypassed just before expiry must not restart the bypass window.
        await shared.GetOrCreateAsync(CacheFeature.MailBody, scope, "m2", _ => ValueTask.FromResult("still source"));
        cache.Time.Advance(tick);

        // Act
        var value = await shared.GetOrCreateAsync(CacheFeature.MailBody, scope, "m3", _ => ValueTask.FromResult("cached again"));

        // Assert
        Assert.Equal("cached again", value);
        Assert.Single(cache.Distributed.Entries);
    }

    [Fact]
    public async Task AfterTheBypassExpiresRemovingAnEntryReachesTheDistributedCache()
    {
        // Arrange
        using var cache = new CacheHarness(failOpen: true);
        var (shared, scope) = await FailOpenAsync(cache);
        cache.Time.Advance(FailOpenDistributedCache.BypassWindow);
        cache.Distributed.Unavailable = false;
        await shared.GetOrCreateAsync(CacheFeature.MailBody, scope, "m3", _ => ValueTask.FromResult("cached again"));

        // Act
        await shared.RemoveAsync(CacheFeature.MailBody, scope, "m3");

        // Assert
        Assert.Empty(cache.Distributed.Entries);
    }

    [Fact]
    public async Task TryGetMissesWithoutStoringAnEntry()
    {
        // Arrange
        using var cache = new CacheHarness();
        var scope = CacheScope.Connection(Alice, "conn1", 0);

        // Act
        var value = await cache.Shared().TryGetAsync<string>(CacheFeature.Agenda, scope, "week");

        // Assert
        Assert.Null(value);
        Assert.Empty(cache.Distributed.Entries);
    }

    [Fact]
    public async Task SetStoresAnEncryptedEntryCappedByItsFeature()
    {
        // Arrange
        using var cache = new CacheHarness();
        var scope = CacheScope.Connection(Alice, "conn1", 0);

        // Act
        await cache.Shared().SetAsync(CacheFeature.Agenda, scope, "week", "private agenda", TimeSpan.FromDays(1));

        // Assert
        var entry = Assert.Single(cache.Distributed.Entries.Values);
        Assert.DoesNotContain("private", Encoding.UTF8.GetString(entry.Value));
        Assert.Equal(TimeSpan.FromHours(1), entry.Options.AbsoluteExpirationRelativeToNow);
    }

    [Fact]
    public async Task TryGetReadsAPushedValueInANewProcess()
    {
        // Arrange
        using var cache = new CacheHarness();
        var scope = CacheScope.Connection(Alice, "conn1", 0);
        await cache.Shared().SetAsync(CacheFeature.Agenda, scope, "week", "private agenda", TimeSpan.FromDays(1));

        // Act
        var value = await cache.Shared().TryGetAsync<string>(CacheFeature.Agenda, scope, "week");

        // Assert
        Assert.Equal("private agenda", value);
    }

    public static TheoryData<CacheScope> OtherOwnersAndGenerations => new()
    {
        CacheScope.Connection(Bob, "conn1", 0),
        CacheScope.Connection(Alice, "conn1", 1),
    };

    [Theory]
    [MemberData(nameof(OtherOwnersAndGenerations))]
    public async Task TryGetMissesAValuePushedForAnotherOwnerOrGeneration(CacheScope readScope)
    {
        // Arrange
        using var cache = new CacheHarness();
        await cache.Shared().SetAsync(CacheFeature.Agenda, CacheScope.Connection(Alice, "conn1", 0), "week", "private agenda", TimeSpan.FromDays(1));

        // Act
        var value = await cache.Shared().TryGetAsync<string>(CacheFeature.Agenda, readScope, "week");

        // Assert
        Assert.Null(value);
    }

    [Fact]
    public async Task TryGetTreatsATamperedValueAsAMiss()
    {
        // Arrange
        using var cache = new CacheHarness();
        var scope = CacheScope.Connection(Alice, "conn1", 0);
        await cache.Shared().SetAsync(CacheFeature.Agenda, scope, "week", "private agenda", TimeSpan.FromDays(1));
        var ciphertext = cache.Distributed.Entries.Values.Single().Value.ToArray();
        ciphertext[^1] ^= 0xFF;
        await cache.Hybrid().SetAsync(SharedCacheKeys.Build(CacheFeature.Agenda, scope, "week"), ciphertext);

        // Act
        var value = await cache.Shared().TryGetAsync<string>(CacheFeature.Agenda, scope, "week");

        // Assert
        Assert.Null(value);
        Assert.Contains(cache.Logs, l => l.Contains("treated as a miss"));
    }

    // Plants ciphertext protected for another purpose under the reader's key, as a key collision or a copied Redis value would.
    private static async Task<byte[]> PlantForeignValueAsync(
        CacheHarness cache, CacheFeature writtenFeature, CacheScope writtenScope, CacheFeature readFeature, CacheScope readScope)
    {
        var foreign = SharedCacheKeys.CreateProtector(cache.Protection, writtenFeature, writtenScope)!
            .Protect(JsonSerializer.SerializeToUtf8Bytes("someone else's content"));
        await cache.Hybrid().SetAsync(SharedCacheKeys.Build(readFeature, readScope, "id"), foreign);
        return foreign;
    }

    private static async Task<(ISharedCache Shared, CacheScope Scope)> FailOpenAsync(CacheHarness cache)
    {
        cache.Distributed.Unavailable = true;
        var scope = CacheScope.Connection(Alice, "conn1", 0);
        var shared = cache.Shared();
        await shared.GetOrCreateAsync(CacheFeature.MailBody, scope, "m1", _ => ValueTask.FromResult("from source"));
        return (shared, scope);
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
