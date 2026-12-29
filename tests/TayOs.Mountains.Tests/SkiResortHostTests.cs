using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using Xunit;

namespace TayOs.Mountains.Tests;

[Trait("Category", "Unit")]
public sealed class SkiResortHostTests
{
    private static readonly SavedSkiResort Stevens = new(1, "Stevens Pass", 47.71, -121.33, 1241, new("https://www.stevenspass.com/"));
    private static readonly SavedSkiResort Crystal = new(2, "Crystal Mountain", 46.93, -121.47, 1341, null);
    private static readonly SavedSkiResort Whistler = new(3, "Whistler", 50.11, -122.95, null, null);

    [Fact]
    public async Task ResortsLoadOnFirstReadAreKeyedByIdAndCarryTheirLinkedFeatures()
    {
        var resorts = new FakeResorts([Stevens, Crystal]);
        await using var test = await TestUser.OpenAsync(resorts);

        Assert.Equal(0, resorts.Reads);
        var listed = await test.User.SkiResorts.ListAsync(default);

        Assert.Equal(1, resorts.Reads);
        Assert.Equal([(1L, "Stevens Pass"), (2L, "Crystal Mountain")], listed.Select(resort => (resort.Id, resort.Name)));
        var stevens = listed[0];
        Assert.Equal((47.71, -121.33, (double?)1241, new Uri("https://www.stevenspass.com/")),
            (stevens.Latitude, stevens.Longitude, stevens.Elevation, stevens.Link));
        Assert.Same(stevens, test.User.Features.GetKeyed<ISkiResort>("1"));
        Assert.Same(stevens, await test.User.SkiResorts.GetAsync(1, default));
        Assert.Null(await test.User.SkiResorts.GetAsync(3, default));
        Assert.Equal(test.User.Id, stevens.Features.GetRequiredFeature<Probe>().OwnerId);
        Assert.Equal(1, resorts.Reads);
    }

    [Fact]
    public async Task AChangeRebuildsOnlyTheChangedResortAndKeepsTheSavedOrder()
    {
        var resorts = new FakeResorts([Stevens, Crystal]);
        await using var test = await TestUser.OpenAsync(resorts);
        var before = await test.User.SkiResorts.ListAsync(default);
        var stevensProbe = before[0].Features.GetRequiredFeature<Probe>();
        var crystalProbe = before[1].Features.GetRequiredFeature<Probe>();

        resorts.Saved = [Stevens, Crystal with { Name = "Crystal" }, Whistler];
        Assert.Same(before[1], (await test.User.SkiResorts.ListAsync(default))[1]);
        test.Publish(ISkiResorts.Resort(2));
        test.Publish(ISkiResorts.Resort(3));

        Assert.False(before[1].ChangeToken.HasChanged);
        var after = await test.User.SkiResorts.ListAsync(default);
        Assert.True(before[1].ChangeToken.HasChanged);
        Assert.False(before[0].ChangeToken.HasChanged);
        Assert.Equal(["Stevens Pass", "Crystal", "Whistler"], after.Select(resort => resort.Name));
        Assert.Same(before[0], after[0]);
        Assert.NotSame(before[1], after[1]);
        Assert.False(stevensProbe.Disposed);
        Assert.True(crystalProbe.Disposed);
        Assert.Equal((1, 2, 1), (Probe.Built(test, 1), Probe.Built(test, 2), Probe.Built(test, 3)));

        resorts.Saved = [Crystal with { Name = "Crystal" }, Whistler];
        test.Publish(ISkiResorts.Resort(1));
        var removed = await test.User.SkiResorts.ListAsync(default);
        Assert.Equal([2L, 3L], removed.Select(resort => resort.Id));
        Assert.Null(test.User.Features.GetKeyed<ISkiResort>("1"));
        Assert.True(stevensProbe.Disposed);
        Assert.True(before[0].ChangeToken.HasChanged);
        Assert.Same(after[1], removed[0]);
    }

    [Fact]
    public async Task AnExpiredWatchWithoutAChangeRebuildsNothing()
    {
        var resorts = new FakeResorts([Stevens]);
        await using var test = await TestUser.OpenAsync(resorts);
        var before = Assert.Single(await test.User.SkiResorts.ListAsync(default));

        test.Publish(ISkiResorts.Changed);

        Assert.Same(before, Assert.Single(await test.User.SkiResorts.ListAsync(default)));
        Assert.Equal(2, resorts.Reads);
        Assert.False(before.Features.GetRequiredFeature<Probe>().Disposed);
    }

    [Fact]
    public async Task ExpiredWatchesWithoutAWriteLeaveEachResortsTokenUnchanged()
    {
        var resorts = new FakeResorts([Stevens, Crystal]);
        await using var test = await TestUser.OpenAsync(resorts);
        var before = await test.User.SkiResorts.ListAsync(default);

        test.Expire(ISkiResorts.Resort(1));
        test.Expire(ISkiResorts.Changed);
        var after = await test.User.SkiResorts.ListAsync(default);
        test.Expire(ISkiResorts.Changed);
        after = await test.User.SkiResorts.ListAsync(default);

        Assert.Equal(3, resorts.Reads);
        Assert.Equal(before, after);
        Assert.All(after, resort => Assert.False(resort.ChangeToken.HasChanged));
    }

    [Fact]
    public async Task TheUserLinkWatchesSavedResortsAndProviderChoicesSoNavigationUpdatesOnAWrite() =>
        Assert.Superset(new HashSet<ChangeTopic> { ISkiResorts.Changed, IUserProviders.Changed }, (await TestUser.OpenWatches()).ToHashSet());

    [Fact]
    public async Task ChangingWhichProvidersAreOnRebuildsEveryResortSoProvidersRebindThem()
    {
        await using var test = await TestUser.OpenAsync(new FakeResorts([Stevens, Crystal]));
        var before = await test.User.SkiResorts.ListAsync(default);

        test.Publish(IUserProviders.Changed);
        Assert.Equal(before, await test.User.SkiResorts.ListAsync(default));

        test.Providers.Enabled.Add("snow");
        test.Publish(IUserProviders.Changed);
        var after = await test.User.SkiResorts.ListAsync(default);

        Assert.Equal([1L, 2L], after.Select(resort => resort.Id));
        Assert.All(before.Zip(after), pair => Assert.NotSame(pair.First, pair.Second));
        Assert.All(before, resort => Assert.True(resort.ChangeToken.HasChanged));
        Assert.Equal((2, 2), (Probe.Built(test, 1), Probe.Built(test, 2)));
    }

    [Fact]
    public async Task DisposingTheUserReleasesEachResortsResources()
    {
        var test = await TestUser.OpenAsync(new FakeResorts([Stevens, Crystal]));
        var probes = (await test.User.SkiResorts.ListAsync(default)).Select(resort => resort.Features.GetRequiredFeature<Probe>()).ToArray();

        await test.DisposeAsync();

        Assert.All(probes, probe => Assert.True(probe.Disposed));
    }

    /// <summary>A provider-style link that records the owner, counts builds and registers a resource for the resort.</summary>
    private sealed class ProbeLink : IFeatureProvider<ISkiResortFeatureContext>
    {
        public ValueTask AddFeaturesAsync(ISkiResortFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            var probe = new Probe(context.OwnerId);
            context.Host.Features.Set(probe);
            context.RegisterForDispose(probe);
            var builds = context.Services.GetRequiredService<Builds>();
            builds.Count[context.Host.Id] = builds.Count.GetValueOrDefault(context.Host.Id) + 1;
            return next();
        }
    }

    private sealed class Builds
    {
        public Dictionary<long, int> Count { get; } = [];
    }

    private sealed class Probe(Guid ownerId) : IAsyncDisposable
    {
        public Guid OwnerId => ownerId;
        public bool Disposed { get; private set; }

        public static int Built(TestUser test, long id) =>
            test.Services.GetRequiredService<Builds>().Count.GetValueOrDefault(id);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeResorts(IReadOnlyList<SavedSkiResort> saved) : ISkiResorts
    {
        public IReadOnlyList<SavedSkiResort> Saved { get; set; } = saved;
        public int Reads { get; private set; }

        public Task<IReadOnlyList<SavedSkiResort>> ListAsync(CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(Saved);
        }

        public Task<(AddSkiResortResult Outcome, long? Id)> AddAsync(NewSkiResort resort, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> RenameAsync(long id, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> RemoveAsync(long id, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>
    /// A user opened through the registered user links with the Mountains module, fake stored resorts and owner changes the
    /// test publishes. As with the platform, publishing a resort's topic also fires watchers of all resorts.
    /// </summary>
    private sealed class TestUser : IAsyncDisposable
    {
        private readonly AsyncServiceScope _scope;
        private readonly Changes _changes = new();
        private Context? _context;

        private TestUser(AsyncServiceScope scope) => _scope = scope;

        public IServiceProvider Services => _scope.ServiceProvider;
        public ITayOsUser User { get; private set; } = default!;
        public FakeProviders Providers { get; } = new();

        public static async Task<TestUser> OpenAsync(ISkiResorts resorts)
        {
            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
            builder.Services.AddLogging().AddSingleton<IOwnerChangePublisher>(new NoChanges()).AddScoped<Builds>();
            builder.TayOs.AddMountains()
                .AddFeatureProvider<IUserFeatureContext, FakeStoreLink>(order: 10)
                .AddFeatureProvider<ISkiResortFeatureContext, ProbeLink>();
            builder.Services.AddSingleton(resorts);
            var root = builder.Services.BuildServiceProvider();
            var test = new TestUser(root.CreateAsyncScope());
            var features = test.Services.GetRequiredService<FeatureHostLifetime>().CreateFeatures();
            features.Set<IUserChanges>(test._changes);
            features.Set<IUserProviders>(test.Providers);
            var user = new OpenedUser(Guid.NewGuid(), features);
            test.User = user;
            test._context = new Context(user, test.Services);
            await test.Services.GetRequiredService<IFeatureChain<IUserFeatureContext>>().AddFeaturesAsync(test._context, default);
            return test;
        }

        public void Publish(ChangeTopic topic) => _changes.Publish(topic);

        /// <summary>Fires the topic's watches as a poll does when no write was seen; the saved data hasn't changed.</summary>
        public void Expire(ChangeTopic topic) => _changes.Publish(topic);

        public static async Task<IReadOnlyList<ChangeTopic>> OpenWatches()
        {
            await using var test = await OpenAsync(new FakeResorts([]));
            return test._context!.Watches;
        }

        public async ValueTask DisposeAsync()
        {
            await Services.GetRequiredService<FeatureHostLifetime>().DisposeAsync();
            await _scope.DisposeAsync();
        }

        private sealed class FakeStoreLink(ISkiResorts resorts) : IFeatureProvider<IUserFeatureContext>
        {
            public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
            {
                context.Host.Features.Set(resorts);
                return next();
            }
        }

        private sealed class Changes : IUserChanges
        {
            private readonly Dictionary<ChangeTopic, CancellationTokenSource> _watches = [];

            public IChangeToken Watch(ChangeTopic topic)
            {
                if (!_watches.TryGetValue(topic, out var source))
                    _watches[topic] = source = new();
                return new CancellationChangeToken(source.Token);
            }

            public void Publish(ChangeTopic topic)
            {
                foreach (var key in new[] { topic, topic with { Alias = null } }.Distinct())
                    if (_watches.Remove(key, out var source))
                        source.Cancel();
            }
        }

        public sealed class FakeProviders : IUserProviders
        {
            public HashSet<string> Enabled { get; } = [];

            public Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct) =>
                Task.FromResult<IReadOnlyList<IntegrationProviderChoice>>(
                    [.. new[] { "snow", "avalanche" }.Select(id => new IntegrationProviderChoice(new(id, id), Enabled.Contains(id)))]);

            public Task<bool> IsEnabledAsync(string providerId, CancellationToken ct) => Task.FromResult(Enabled.Contains(providerId));
            public Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct) => throw new NotSupportedException();
        }

        private sealed class NoChanges : IOwnerChangePublisher
        {
            public void Publish(Guid ownerId, ChangeTopic topic) { }
        }

        private sealed record OpenedUser(Guid Id, IFeatureCollection Features) : ITayOsUser
        {
            public IChangeToken ChangeToken => NullChangeToken.Singleton;
        }

        private sealed record Context(ITayOsUser Host, IServiceProvider Services) : IUserFeatureContext
        {
            public List<ChangeTopic> Watches { get; } = [];

            public void Watch(ChangeTopic topic) => Watches.Add(topic);
        }
    }
}
