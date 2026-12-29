using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components.Panes.Traffic;
using TayOs.Services;
using TayOs.Traffic;
using TayOs.Weather;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class TrafficPaneSourceTests
{
    private static readonly IntegrationProvider Provider = new("catalog", "Camera catalog");

    [Fact]
    public async Task UntilTheOwnerEnablesTheProviderTheCatalogIsNeverRead()
    {
        var (user, cameras, choices) = User();
        var catalog = Catalog();
        cameras.ListAsync(default).Returns([new SavedTrafficCamera(1, Provider.Id, "8205", "Summit")]);

        var data = await Inputs(user, catalog).ReadAsync(default);

        Assert.Equal(new TrafficSettingsData("Camera catalog", false, data.Cameras), data);
        Assert.Equal(new TrafficCameraRow(1, "8205", "Summit", false), Assert.Single(data.Cameras));
        await choices.Received(1).IsEnabledAsync(Provider.Id, Arg.Any<CancellationToken>());
        Assert.DoesNotContain(catalog.ReceivedCalls(), call => call.GetMethodInfo().Name is
            nameof(ITrafficCameraCatalog.SearchAsync) or nameof(ITrafficCameraCatalog.FindAsync)
            or nameof(ITrafficCameraCatalog.ListGroupsAsync) or nameof(ITrafficCameraCatalog.ListGroupAsync)
            or nameof(ITrafficCameraCatalog.ListLocatedAsync));

        var weather = Weather(user, Place(1, "Home", 0, 0));
        var inputs = Inputs(user, catalog);
        await Assert.ThrowsAsync<ProviderDisabledException>(() => inputs.ListLocatedAsync(default));
        await Assert.ThrowsAsync<ProviderDisabledException>(() => inputs.ListNearbyAsync(default));
        await weather.DidNotReceiveWithAnyArgs().ListAsync(default);
        await catalog.DidNotReceiveWithAnyArgs().ListLocatedAsync(default!, default);
    }

    [Fact]
    public async Task NearbyUsesTheOwnersLocationsAndOnlyReturnsTheClosestTenWithinTwentyFiveKilometers()
    {
        var (user, _, choices) = User();
        choices.IsEnabledAsync(Provider.Id, Arg.Any<CancellationToken>()).Returns(true);
        var catalog = Catalog();
        Weather(user, Place(1, "Home", 0, 0), Place(2, "Work", 0, 1), Place(3, "Away", 42, 30));
        catalog.ListLocatedAsync(user, Arg.Any<CancellationToken>()).Returns([
            Camera("outside", 0.2249), Camera("inside", 0.2248), Camera("nearest", -0.05), new("unlocated", "No coordinates"),
            .. Enumerable.Range(1, 11).Reverse().Select(index => Camera($"work-{index}", 1 + index * 0.001)),
        ]);

        var nearby = await Inputs(user, catalog).ListNearbyAsync(default);

        Assert.Equal(["Home", "Work", "Away"], nearby.Select(place => place.Name));
        Assert.Equal(["nearest", "inside"], nearby[0].Cameras.Select(entry => entry.Camera.CameraId));
        Assert.InRange(nearby[0].Cameras[1].DistanceKm, 24.99, 25);
        Assert.Equal(Enumerable.Range(1, 10).Select(index => $"work-{index}"),
            nearby[1].Cameras.Select(entry => entry.Camera.CameraId));
        Assert.Empty(nearby[2].Cameras);

        static TrafficCameraListing Camera(string id, double longitude) => new(id, id) { Location = new(0, longitude) };
    }

    [Fact]
    public async Task NearbyDoesNotReadTheCatalogWithoutSavedPlaces()
    {
        var (user, _, choices) = User();
        choices.IsEnabledAsync(Provider.Id, Arg.Any<CancellationToken>()).Returns(true);
        var catalog = Catalog();
        var inputs = Inputs(user, catalog);

        Assert.Empty(await inputs.ListNearbyAsync(default));
        Weather(user);
        Assert.Empty(await inputs.ListNearbyAsync(default));
        await catalog.DidNotReceiveWithAnyArgs().ListLocatedAsync(default!, default);
    }

    [Fact]
    public async Task OnlyCamerasTheEnabledCatalogNoLongerListsAreMarked()
    {
        var (user, cameras, choices) = User();
        choices.IsEnabledAsync(Provider.Id, Arg.Any<CancellationToken>()).Returns(true);
        var catalog = Catalog();
        catalog.IsListedInCache("8205").Returns(true);
        catalog.IsListedInCache("1234").Returns(false);
        cameras.ListAsync(default).Returns([
            new SavedTrafficCamera(1, Provider.Id, "8205", "Summit"),
            new SavedTrafficCamera(2, Provider.Id, "1234", "Retired"),
            new SavedTrafficCamera(3, "other", "1234", "Elsewhere"),
        ]);

        var data = await Inputs(user, catalog).ReadAsync(default);

        Assert.True(data.Enabled);
        Assert.Equal([new(1, "8205", "Summit", false), new(2, "1234", "Retired", true), new(3, null, "Elsewhere", false)], data.Cameras);
        await catalog.DidNotReceiveWithAnyArgs().FindAsync(default!, default!, default);
    }

    [Fact]
    public async Task AnUnavailableCatalogMarksNothingAndAddsUseTheCatalogsSource()
    {
        var (user, cameras, choices) = User();
        choices.IsEnabledAsync(Provider.Id, Arg.Any<CancellationToken>()).Returns(true);
        var catalog = Catalog();
        cameras.ListAsync(default).Returns([new SavedTrafficCamera(1, Provider.Id, "8205", "Summit")]);
        var inputs = Inputs(user, catalog);

        Assert.False(Assert.Single((await inputs.ReadAsync(default)).Cameras).NoLongerListed);

        var camera = new TrafficCameraListing("9000", "Bridge");
        cameras.AddAsync(Provider.Id, camera, default).Returns(AddTrafficCameraResult.Added);
        Assert.Equal(AddTrafficCameraResult.Added, await inputs.AddAsync(camera, default));
    }

    [Fact]
    public async Task WithoutACatalogTheTabIsOffAndSearchIsUnavailable()
    {
        var (user, cameras, _) = User();
        cameras.ListAsync(default).Returns([]);
        var inputs = Inputs(user, null);

        var data = await inputs.ReadAsync(default);
        Assert.Equal((null, false), (data.ProviderName, data.Enabled));
        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => inputs.SearchAsync("I-90", default));
    }

    [Fact]
    public async Task ThePaneReadsNoSnapshotUntilTheOwnerEnablesTheProvider()
    {
        var (user, cameras, _) = User();
        cameras.ListAsync(default).Returns([new SavedTrafficCamera(1, Provider.Id, "8205", "Summit")]);
        var snapshots = Snapshots();

        var data = await PaneInputs(user, snapshots).ReadAsync(default);

        Assert.Equal(("Camera catalog", false, null), (data.ProviderName, data.Enabled, data.Credit));
        Assert.Empty(data.Cameras);
        await snapshots.DidNotReceiveWithAnyArgs().ReadAsync(default!, default!, default);
    }

    [Fact]
    public async Task ThePaneReadsSnapshotsOnlyForTheProvidersSavedCamerasInSavedOrder()
    {
        var (user, cameras, choices) = User();
        choices.IsEnabledAsync(Provider.Id, Arg.Any<CancellationToken>()).Returns(true);
        cameras.ListAsync(default).Returns([
            new SavedTrafficCamera(2, Provider.Id, "9000", "Bridge"),
            new SavedTrafficCamera(1, Provider.Id, "8205", "Summit"),
            new SavedTrafficCamera(3, "other", "8205", "Elsewhere"),
        ]);
        var snapshots = Snapshots();
        var bridge = new TrafficSnapshot(TrafficSnapshotState.Available, "/images/bridge", null);
        snapshots.ReadAsync(user, "9000", Arg.Any<CancellationToken>()).Returns(bridge);
        snapshots.ReadAsync(user, "8205", Arg.Any<CancellationToken>())
            .Returns<TrafficSnapshot>(_ => throw new ProviderDisabledException(Provider.DisplayName));

        var data = await PaneInputs(user, snapshots).ReadAsync(default);

        Assert.True(data.Enabled);
        Assert.Same(snapshots.Credit, data.Credit);
        Assert.Equal([new(2, "Bridge", bridge), new(1, "Summit", TrafficSnapshot.Unavailable), new(3, "Elsewhere", TrafficSnapshot.Unavailable)],
            data.Cameras);
        await snapshots.Received(2).ReadAsync(user, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private static ITrafficSnapshotReader Snapshots()
    {
        var snapshots = Substitute.For<ITrafficSnapshotReader>();
        snapshots.Provider.Returns(Provider);
        snapshots.Credit.Returns(new TrafficImageCredit("Images from the catalog", new("https://catalog.example/cameras")));
        return snapshots;
    }

    private static ITrafficPaneInputs PaneInputs(ITayOsUser user, ITrafficSnapshotReader snapshots)
    {
        TrafficPaneSource.Attach(user, new ServiceCollection().AddSingleton(snapshots).BuildServiceProvider());
        return user.Features.GetRequiredFeature<ITrafficPaneInputs>();
    }

    private static ITrafficCameraCatalog Catalog()
    {
        var catalog = Substitute.For<ITrafficCameraCatalog>();
        catalog.Provider.Returns(Provider);
        return catalog;
    }

    private static IUserWeatherPlaces Weather(ITayOsUser user, params IWeatherPlace[] places)
    {
        var weather = Substitute.For<IUserWeatherPlaces>();
        weather.ListAsync(Arg.Any<CancellationToken>()).Returns(places);
        user.Features.Set(weather);
        return weather;
    }

    private static IWeatherPlace Place(long id, string name, double latitude, double longitude)
    {
        var place = Substitute.For<IWeatherPlace>();
        place.Id.Returns(id);
        place.Name.Returns(name);
        place.Latitude.Returns(latitude);
        place.Longitude.Returns(longitude);
        return place;
    }

    private static ITrafficSettingsInputs Inputs(ITayOsUser user, ITrafficCameraCatalog? catalog)
    {
        var services = new ServiceCollection();
        if (catalog is not null)
            services.AddSingleton(catalog);
        TrafficPaneSource.Attach(user, services.BuildServiceProvider());
        return user.Features.GetRequiredFeature<ITrafficSettingsInputs>();
    }

    private static (ITayOsUser User, ITrafficCameras Cameras, IUserProviders Choices) User()
    {
        var user = Substitute.For<ITayOsUser>();
        var features = new FeatureCollection();
        user.Features.Returns(features);
        var cameras = Substitute.For<ITrafficCameras>();
        var choices = Substitute.For<IUserProviders>();
        features.Set(cameras);
        features.Set(choices);
        return (user, cameras, choices);
    }
}
