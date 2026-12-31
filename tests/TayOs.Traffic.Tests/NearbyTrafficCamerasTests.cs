using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using TayOs.Models;
using TayOs.Mountains;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Testing.Fakes;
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
        // Arrange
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
        await using var host = CreateHost([catalog], [reader]);
        var feature = await BindAsync(host, new Choices([Wsdot.Id]));

        // Act
        var list = await feature!.ReadAsync(default);

        // Assert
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
        // Arrange
        var wsdot = new FakeCatalog(Wsdot, At("w-near", 0.02), At("w-far", 0.1));
        var odot = new FakeCatalog(Odot, At("o-mid", 0.05));
        var disabled = new FakeCatalog(new("idaho", "Idaho 511"), At("i-nearest", 0.001));
        var wsdotReader = new FakeReader(Wsdot);
        var disabledReader = new FakeReader(disabled.Provider);
        await using var host = CreateHost([wsdot, odot, disabled], [wsdotReader, disabledReader]);
        var feature = await BindAsync(host, new Choices([Wsdot.Id, Odot.Id]));

        // Act
        var list = await feature!.ReadAsync(default);

        // Assert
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
        // Arrange
        var wsdot = new FakeCatalog(Wsdot, At("w", 0.02));
        var odot = new FakeCatalog(Odot, At("o", 0.01)) { Unavailable = true };
        await using var host = CreateHost([wsdot, odot], [new FakeReader(Wsdot)]);
        var feature = await BindAsync(host, new Choices([Wsdot.Id, Odot.Id]));

        // Act
        var list = await feature!.ReadAsync(default);

        // Assert
        Assert.Equal(["w"], list.Cameras.Select(camera => camera.Camera.CameraId));
        Assert.Equal((2, 1), (list.EnabledSources, list.UnavailableSources));
    }

    [Theory]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 1)]
    public async Task CamerasAreNotListedOrReadUntilTheOwnerEnablesNearbyCamerasAndASource(
        bool nearbyOn, bool sourceEnabled, int expectedProviderReads)
    {
        // Arrange
        var catalog = new FakeCatalog(Wsdot, At("w", 0.01));
        var reader = new FakeReader(Wsdot);
        var providers = new Choices(sourceEnabled ? [Wsdot.Id] : []);
        await using var host = CreateHost([catalog], [reader]);
        var feature = await BindAsync(host, providers, nearbyOn);
        var expected = nearbyOn ? NearbyTrafficCameraList.NoSources : NearbyTrafficCameraList.TurnedOff;

        // Act
        var list = await feature!.ReadAsync(default);

        // Assert
        Assert.Same(expected, list);
        Assert.Equal(nearbyOn, list.TurnedOn);
        Assert.Equal(expectedProviderReads, providers.Reads);
        Assert.Equal(0, catalog.Reads);
        Assert.Empty(reader.Reads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BindingReadsNothingAndNeedsARegisteredCatalog(bool registerCatalog)
    {
        // Arrange
        var catalog = new FakeCatalog(Wsdot, At("w", 0.01));
        var reader = new FakeReader(Wsdot);
        var providers = new Choices([Wsdot.Id]);
        await using var host = CreateHost(registerCatalog ? [catalog] : [], [reader]);

        // Act
        var feature = await BindAsync(host, providers);

        // Assert
        Assert.Equal(registerCatalog, feature is not null);
        Assert.Equal(0, catalog.Reads);
        Assert.Empty(reader.Reads);
        Assert.Equal(0, providers.Reads);
    }

    [Fact]
    public async Task ADisabledReaderLeavesTheCameraUnavailable()
    {
        // Arrange
        var reader = new FakeReader(Wsdot) { Disabled = true };
        await using var host = CreateHost([new FakeCatalog(Wsdot, At("w", 0.01))], [reader]);
        var feature = await BindAsync(host, new Choices([Wsdot.Id]));

        // Act
        var list = await feature!.ReadAsync(default);

        // Assert
        var camera = Assert.Single(list.Cameras);
        Assert.Equal(TrafficSnapshot.Unavailable, camera.Snapshot);
    }

    private static TrafficCameraListing At(string id, double northOffset) =>
        new(id, $"Camera {id}") { Location = new(Latitude + northOffset, Longitude) };

    private static TayOsTestHost CreateHost(IReadOnlyList<FakeCatalog> catalogs, IReadOnlyList<FakeReader> readers)
    {
        var host = new TayOsTestHost();
        foreach (var catalog in catalogs)
            host.With<ITrafficCameraCatalog>(catalog);
        foreach (var reader in readers)
            host.With<ITrafficSnapshotReader>(reader);
        return host.Configure(builder => builder.AddTraffic());
    }

    private static async Task<INearbyTrafficCameras?> BindAsync(TayOsTestHost host, Choices providers, bool nearbyOn = true)
    {
        var user = await host.OpenUserAsync(seed: features => features.Set<IUserProviders>(providers));
        user.Features.Set<ITrafficPreferences>(new Preferences(nearbyOn));
        var resort = new Resort();
        await user.Services.GetRequiredService<IFeatureChain<ISkiResortFeatureContext>>()
            .AddFeaturesAsync(new Context(resort, user.Services, user), default);
        return resort.Features.Get<INearbyTrafficCameras>();
    }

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
