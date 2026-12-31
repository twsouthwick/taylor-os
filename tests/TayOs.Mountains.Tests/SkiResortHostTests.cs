using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Testing.Fakes;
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
        // Arrange
        var resorts = new FakeResorts([Stevens, Crystal]);
        await using var host = CreateHost(resorts);
        await using var user = await host.OpenUserAsync();
        var readsBeforeListing = resorts.Reads;

        // Act
        var listed = await user.SkiResorts.ListAsync(default);

        // Assert
        Assert.Equal(0, readsBeforeListing);
        Assert.Equal(1, resorts.Reads);
        Assert.Equal([(1L, "Stevens Pass"), (2L, "Crystal Mountain")], listed.Select(resort => (resort.Id, resort.Name)));
        var stevens = listed[0];
        Assert.Equal((47.71, -121.33, (double?)1241, new Uri("https://www.stevenspass.com/")),
            (stevens.Latitude, stevens.Longitude, stevens.Elevation, stevens.Link));
        Assert.Same(stevens, user.Features.GetKeyed<ISkiResort>("1"));
        Assert.Equal(user.Id, stevens.Features.GetRequiredFeature<Probe>().OwnerId);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task LookingUpAResortUsesTheAlreadyLoadedEntries(long id)
    {
        // Arrange
        var resorts = new FakeResorts([Stevens, Crystal]);
        await using var host = CreateHost(resorts);
        await using var user = await host.OpenUserAsync();
        var listed = await user.SkiResorts.ListAsync(default);
        var expected = listed.SingleOrDefault(resort => resort.Id == id);

        // Act
        var found = await user.SkiResorts.GetAsync(id, default);

        // Assert
        Assert.Same(expected, found);
        Assert.Equal(1, resorts.Reads);
    }

    [Fact]
    public async Task AnUnannouncedStoreChangeLeavesTheLoadedResortUnchanged()
    {
        // Arrange
        var resorts = new FakeResorts([Stevens, Crystal]);
        await using var host = CreateHost(resorts);
        await using var user = await host.OpenUserAsync();
        var before = await user.SkiResorts.ListAsync(default);
        resorts.Saved = [Stevens, Crystal with { Name = "Crystal" }];

        // Act
        var after = await user.SkiResorts.ListAsync(default);

        // Assert
        Assert.Same(before[1], after[1]);
    }

    [Fact]
    public async Task AChangeRebuildsOnlyTheChangedResortAndKeepsTheSavedOrder()
    {
        // Arrange
        var resorts = new FakeResorts([Stevens, Crystal]);
        await using var host = CreateHost(resorts);
        await using var user = await host.OpenUserAsync();
        var before = await user.SkiResorts.ListAsync(default);
        var stevensProbe = before[0].Features.GetRequiredFeature<Probe>();
        var crystalProbe = before[1].Features.GetRequiredFeature<Probe>();

        resorts.Saved = [Stevens, Crystal with { Name = "Crystal" }, Whistler];
        host.Changes.Publish(user.Id, ISkiResorts.Resort(2));
        host.Changes.Publish(user.Id, ISkiResorts.Resort(3));
        var changedBeforeListing = before[1].ChangeToken.HasChanged;

        // Act
        var after = await user.SkiResorts.ListAsync(default);

        // Assert
        Assert.False(changedBeforeListing);
        Assert.True(before[1].ChangeToken.HasChanged);
        Assert.False(before[0].ChangeToken.HasChanged);
        Assert.Equal(["Stevens Pass", "Crystal", "Whistler"], after.Select(resort => resort.Name));
        Assert.Same(before[0], after[0]);
        Assert.NotSame(before[1], after[1]);
        Assert.False(stevensProbe.Disposed);
        Assert.True(crystalProbe.Disposed);
        Assert.Equal((1, 2, 1), (Probe.Built(user, 1), Probe.Built(user, 2), Probe.Built(user, 3)));
    }

    [Fact]
    public async Task RemovingAResortReleasesItsResourcesAndKeepsTheOtherResort()
    {
        // Arrange
        var resorts = new FakeResorts([Stevens, Crystal, Whistler]);
        await using var host = CreateHost(resorts);
        await using var user = await host.OpenUserAsync();
        var before = await user.SkiResorts.ListAsync(default);
        var stevensProbe = before[0].Features.GetRequiredFeature<Probe>();
        resorts.Saved = [Crystal, Whistler];
        host.Changes.Publish(user.Id, ISkiResorts.Resort(1));

        // Act
        var removed = await user.SkiResorts.ListAsync(default);

        // Assert
        Assert.Equal([2L, 3L], removed.Select(resort => resort.Id));
        Assert.Null(user.Features.GetKeyed<ISkiResort>("1"));
        Assert.True(stevensProbe.Disposed);
        Assert.True(before[0].ChangeToken.HasChanged);
        Assert.Same(before[1], removed[0]);
    }

    [Fact]
    public async Task AnExpiredWatchWithoutAChangeRebuildsNothing()
    {
        // Arrange
        var resorts = new FakeResorts([Stevens]);
        await using var host = CreateHost(resorts);
        await using var user = await host.OpenUserAsync();
        var before = (await user.SkiResorts.ListAsync(default)).Single();
        host.Changes.Expire(user.Id, ISkiResorts.Changed);

        // Act
        var after = await user.SkiResorts.ListAsync(default);

        // Assert
        Assert.Same(before, Assert.Single(after));
        Assert.Equal(2, resorts.Reads);
        Assert.False(before.Features.GetRequiredFeature<Probe>().Disposed);
    }

    [Fact]
    public async Task AProviderNotificationWithoutAnEnablementChangeKeepsEveryResort()
    {
        // Arrange
        await using var host = CreateHost(new FakeResorts([Stevens, Crystal]));
        await using var user = await host.OpenUserAsync();
        var before = await user.SkiResorts.ListAsync(default);
        host.Changes.Publish(user.Id, IUserProviders.Changed);

        // Act
        var after = await user.SkiResorts.ListAsync(default);

        // Assert
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task ExpiredWatchesWithoutAWriteLeaveEachResortsTokenUnchanged()
    {
        // Arrange
        var resorts = new FakeResorts([Stevens, Crystal]);
        await using var host = CreateHost(resorts);
        await using var user = await host.OpenUserAsync();
        var before = await user.SkiResorts.ListAsync(default);
        host.Changes.Expire(user.Id, ISkiResorts.Resort(1));
        await user.SkiResorts.ListAsync(default);
        host.Changes.Expire(user.Id, ISkiResorts.Changed);

        // Act
        var after = await user.SkiResorts.ListAsync(default);

        // Assert
        Assert.Equal(2, resorts.Reads);
        Assert.Equal(before, after);
        Assert.All(after, resort => Assert.False(resort.ChangeToken.HasChanged));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AResortOrProviderChangeInvalidatesTheUsersNavigation(bool resortChange)
    {
        // Arrange
        await using var host = CreateHost(new FakeResorts([]));
        await using var user = await host.OpenUserAsync();
        var navigation = user.ChangeToken;

        // Act
        host.Changes.Publish(user.Id, resortChange ? ISkiResorts.Changed : IUserProviders.Changed);

        // Assert
        Assert.True(navigation.HasChanged);
    }

    [Fact]
    public async Task ChangingWhichProvidersAreOnRebuildsEveryResortSoProvidersRebindThem()
    {
        // Arrange
        var providers = new FakeProviders();
        await using var host = CreateHost(new FakeResorts([Stevens, Crystal]), providers);
        await using var user = await host.OpenUserAsync();
        var before = await user.SkiResorts.ListAsync(default);
        providers.Enabled.Add("snow");
        host.Changes.Publish(user.Id, IUserProviders.Changed);

        // Act
        var after = await user.SkiResorts.ListAsync(default);

        // Assert
        Assert.Equal([1L, 2L], after.Select(resort => resort.Id));
        Assert.All(before.Zip(after), pair => Assert.NotSame(pair.First, pair.Second));
        Assert.All(before, resort => Assert.True(resort.ChangeToken.HasChanged));
        Assert.Equal((2, 2), (Probe.Built(user, 1), Probe.Built(user, 2)));
    }

    [Fact]
    public async Task DisposingTheUserReleasesEachResortsResources()
    {
        // Arrange
        await using var host = CreateHost(new FakeResorts([Stevens, Crystal]));
        await using var user = await host.OpenUserAsync();
        var probes = (await user.SkiResorts.ListAsync(default)).Select(resort => resort.Features.GetRequiredFeature<Probe>()).ToArray();

        // Act
        await user.DisposeAsync();

        // Assert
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

        public static int Built(TayOsTestHost.OpenedUser user, long id) =>
            user.Services.GetRequiredService<Builds>().Count.GetValueOrDefault(id);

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

    private static TayOsTestHost CreateHost(ISkiResorts resorts, FakeProviders? providers = null) =>
        new TayOsTestHost().With(resorts).With<IUserProviders>(providers ?? new FakeProviders())
            .Configure(tayOs =>
            {
                tayOs.Builder.Services.AddScoped<Builds>();
                tayOs.AddMountains()
                    .AddFeatureProvider<IUserFeatureContext, FakeStoreLink>(order: 10)
                    .AddFeatureProvider<ISkiResortFeatureContext, ProbeLink>();
            });

    private sealed class FakeStoreLink(ISkiResorts resorts) : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            context.Host.Features.Set(resorts);
            return next();
        }
    }

    private sealed class FakeProviders : IUserProviders
    {
        public HashSet<string> Enabled { get; } = [];

        public Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<IntegrationProviderChoice>>(
                [.. new[] { "snow", "avalanche" }.Select(id => new IntegrationProviderChoice(new(id, id), Enabled.Contains(id)))]);

        public Task<bool> IsEnabledAsync(string providerId, CancellationToken ct) => Task.FromResult(Enabled.Contains(providerId));
        public Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct) => throw new NotSupportedException();
    }
}
