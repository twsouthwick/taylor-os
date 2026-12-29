using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using TayOs.Models;
using TayOs.Mountains;
using TayOs.Plugins;
using TayOs.Services;
using Xunit;

namespace TayOs.Traffic.Tests;

[Trait("Category", "Unit")]
public sealed class NearbyTrafficCamerasTests
{
    // Stevens Pass. A degree of latitude is about 111 km, so 0.1° is about 11 km.
    private const double Latitude = 47.745, Longitude = -121.089;
    private static readonly IntegrationProvider Wsdot = new("wsdot", "WSDOT");
    private static readonly IntegrationProvider Odot = new("odot", "ODOT");
    private static readonly DateTimeOffset Captured = new(2026, 12, 29, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task UpToFourLocatedCamerasWithin25KmAreChosenNearestFirstWithTheirSnapshotsAndCredit()
    {
        var catalog = new FakeCatalog(Wsdot,
            At("far", 0.3),
            At("third", 0.12),
            At("first", 0.01),
            new("no-location", "No location"),
            At("fifth", 0.2),
            At("second", 0.05),
            At("fourth", 0.15),
            At("bad-location", 0) with { Location = new TrafficCameraLocation(91, 0) });
        var reader = new FakeReader(Wsdot);
        var test = await BindAsync([catalog], [reader], enabled: [Wsdot.Id]);

        var list = await test.Feature!.ReadAsync(default);

        Assert.Equal(["first", "second", "third", "fourth"], list.Cameras.Select(camera => camera.Camera.CameraId));
        Assert.All(list.Cameras, camera => Assert.InRange(camera.DistanceKm, 0, INearbyTrafficCameras.RadiusKm));
        Assert.Equal(["first", "second", "third", "fourth"], reader.Reads);
        var first = list.Cameras[0];
        Assert.Equal(("wsdot", "WSDOT", TrafficSnapshotState.Available, "Images by wsdot"),
            (first.Source, first.SourceName, first.Snapshot.State, first.Credit?.Text));
        Assert.Equal((1, 0), (list.EnabledSources, list.UnavailableSources));
    }

    [Fact]
    public async Task CamerasFromEveryEnabledSourceAreMergedAndADisabledSourceIsNeitherListedNorRead()
    {
        var wsdot = new FakeCatalog(Wsdot, At("w-near", 0.02), At("w-far", 0.1));
        var odot = new FakeCatalog(Odot, At("o-mid", 0.05));
        var disabled = new FakeCatalog(new("idaho", "Idaho 511"), At("i-nearest", 0.001));
        var wsdotReader = new FakeReader(Wsdot);
        var disabledReader = new FakeReader(disabled.Provider);
        var test = await BindAsync([wsdot, odot, disabled], [wsdotReader, disabledReader], enabled: [Wsdot.Id, Odot.Id]);

        var list = await test.Feature!.ReadAsync(default);

        Assert.Equal(["w-near", "o-mid", "w-far"], list.Cameras.Select(camera => camera.Camera.CameraId));
        Assert.Equal([Wsdot.Id, Odot.Id, Wsdot.Id], list.Cameras.Select(camera => camera.Source));
        Assert.Equal((2, 0), (list.EnabledSources, list.UnavailableSources));
        Assert.Equal(0, disabled.Reads);
        Assert.Empty(disabledReader.Reads);

        // ODOT has no snapshot reader here, so its camera shows as unavailable with its source name and no credit.
        var oregon = list.Cameras[1];
        Assert.Equal((TrafficSnapshotState.Unavailable, "ODOT", (TrafficImageCredit?)null),
            (oregon.Snapshot.State, oregon.SourceName, oregon.Credit));
    }

    [Fact]
    public async Task AnUnreadableSourceIsCountedAndTheOthersStillShow()
    {
        var wsdot = new FakeCatalog(Wsdot, At("w", 0.02));
        var odot = new FakeCatalog(Odot, At("o", 0.01)) { Unavailable = true };
        var test = await BindAsync([wsdot, odot], [new FakeReader(Wsdot)], enabled: [Wsdot.Id, Odot.Id]);

        var list = await test.Feature!.ReadAsync(default);

        Assert.Equal(["w"], list.Cameras.Select(camera => camera.Camera.CameraId));
        Assert.Equal((2, 1), (list.EnabledSources, list.UnavailableSources));
    }

    [Fact]
    public async Task UntilTheOwnerTurnsNearbyCamerasOnNoProviderChoiceCatalogOrSnapshotIsRead()
    {
        var catalog = new FakeCatalog(Wsdot, At("w", 0.01));
        var reader = new FakeReader(Wsdot);
        var test = await BindAsync([catalog], [reader], enabled: [Wsdot.Id], nearbyOn: false);

        var list = await test.Feature!.ReadAsync(default);

        Assert.Same(NearbyTrafficCameraList.TurnedOff, list);
        Assert.False(list.TurnedOn);
        Assert.Equal(0, test.Providers.Reads);
        Assert.Equal(0, catalog.Reads);
        Assert.Empty(reader.Reads);
    }

    [Fact]
    public async Task WithNoEnabledSourceNothingIsListedOrRead()
    {
        var catalog = new FakeCatalog(Wsdot, At("w", 0.01));
        var reader = new FakeReader(Wsdot);
        var test = await BindAsync([catalog], [reader], enabled: []);

        Assert.Same(NearbyTrafficCameraList.NoSources, await test.Feature!.ReadAsync(default));
        Assert.Equal(0, catalog.Reads);
        Assert.Empty(reader.Reads);
    }

    [Fact]
    public async Task BindingReadsNothingAndNeedsARegisteredCatalog()
    {
        var catalog = new FakeCatalog(Wsdot, At("w", 0.01));
        var reader = new FakeReader(Wsdot);
        var bound = await BindAsync([catalog], [reader], enabled: [Wsdot.Id]);

        Assert.NotNull(bound.Feature);
        Assert.Equal(0, catalog.Reads);
        Assert.Empty(reader.Reads);
        Assert.Equal(0, bound.Providers.Reads);

        Assert.Null((await BindAsync([], [reader], enabled: [Wsdot.Id])).Feature);
    }

    [Fact]
    public async Task ADisabledReaderLeavesTheCameraUnavailable()
    {
        var reader = new FakeReader(Wsdot) { Disabled = true };
        var test = await BindAsync([new FakeCatalog(Wsdot, At("w", 0.01))], [reader], enabled: [Wsdot.Id]);

        var camera = Assert.Single((await test.Feature!.ReadAsync(default)).Cameras);

        Assert.Equal(TrafficSnapshot.Unavailable, camera.Snapshot);
    }

    private static TrafficCameraListing At(string id, double northOffset) =>
        new(id, $"Camera {id}") { Location = new(Latitude + northOffset, Longitude) };

    private static async Task<Bound> BindAsync(IReadOnlyList<FakeCatalog> catalogs, IReadOnlyList<FakeReader> readers,
        IReadOnlyList<string> enabled, bool nearbyOn = true)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddTraffic();
        foreach (var catalog in catalogs)
            builder.Services.AddSingleton<ITrafficCameraCatalog>(catalog);
        foreach (var reader in readers)
            builder.Services.AddSingleton<ITrafficSnapshotReader>(reader);
        var services = builder.Services.BuildServiceProvider().CreateScope().ServiceProvider;
        var providers = new Choices(enabled);
        var user = new TestUser();
        user.Features.Set<IUserProviders>(providers);
        user.Features.Set<ITrafficPreferences>(new Preferences(nearbyOn));
        var resort = new Resort();
        await services.GetRequiredService<IFeatureChain<ISkiResortFeatureContext>>()
            .AddFeaturesAsync(new Context(resort, services, user), default);
        return new(resort.Features.Get<INearbyTrafficCameras>(), providers);
    }

    private sealed record Bound(INearbyTrafficCameras? Feature, Choices Providers);

    private sealed class Preferences(bool on) : ITrafficPreferences
    {
        public Task<bool> ReadNearbyResortCamerasAsync(CancellationToken ct) => Task.FromResult(on);
        public Task SetNearbyResortCamerasAsync(bool show, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class FakeCatalog(IntegrationProvider provider, params TrafficCameraListing[] cameras) : ITrafficCameraCatalog
    {
        public IntegrationProvider Provider => provider;
        public bool Unavailable { get; init; }
        public int Reads { get; private set; }

        public Task<IReadOnlyList<TrafficCameraListing>> ListLocatedAsync(ITayOsUser user, CancellationToken ct)
        {
            Reads++;
            return Unavailable ? throw new TrafficCatalogUnavailableException()
                : Task.FromResult<IReadOnlyList<TrafficCameraListing>>(cameras);
        }

        public Task<IReadOnlyList<TrafficCameraListing>> SearchAsync(ITayOsUser user, string query, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<TrafficCameraListing?> FindAsync(ITayOsUser user, string cameraId, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class FakeReader(IntegrationProvider provider) : ITrafficSnapshotReader
    {
        public bool Disabled { get; init; }
        public List<string> Reads { get; } = [];
        public IntegrationProvider Provider => provider;
        public TrafficImageCredit Credit { get; } = new($"Images by {provider.Id}", new($"https://{provider.Id}.example.test/"));

        public Task<TrafficSnapshot> ReadAsync(ITayOsUser user, string cameraId, CancellationToken ct) =>
            throw new InvalidOperationException("Nearby cameras aren't saved.");

        public Task<TrafficSnapshot> ReadListedAsync(ITayOsUser user, string cameraId, CancellationToken ct)
        {
            if (Disabled)
                throw new ProviderDisabledException(provider.DisplayName);
            Reads.Add(cameraId);
            return Task.FromResult(new TrafficSnapshot(TrafficSnapshotState.Available, $"/images/{cameraId}", Captured));
        }
    }

    private sealed class Choices(IReadOnlyList<string> enabled) : IUserProviders
    {
        public int Reads { get; private set; }

        public Task<bool> IsEnabledAsync(string providerId, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(enabled.Contains(providerId));
        }

        public Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class TestUser : ITayOsUser
    {
        public Guid Id { get; } = Guid.NewGuid();
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed class Resort : ISkiResort
    {
        public long Id => 1;
        public string Name => "Stevens Pass";
        public double Latitude => NearbyTrafficCamerasTests.Latitude;
        public double Longitude => NearbyTrafficCamerasTests.Longitude;
        public double? Elevation => 1241;
        public Uri? Link => null;
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed record Context(ISkiResort Host, IServiceProvider Services, ITayOsUser User) : ISkiResortFeatureContext;
}
