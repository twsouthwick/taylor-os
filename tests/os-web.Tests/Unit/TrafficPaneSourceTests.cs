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
    private static readonly IntegrationProvider Other = new("other", "Other cameras");

    [Fact]
    public async Task UntilTheOwnerEnablesTheProviderTheCatalogIsNeverRead()
    {
        // Arrange
        var (user, cameras, choices) = User();
        var catalog = Catalog();
        cameras.ListAsync(default).Returns([new SavedTrafficCamera(1, Provider.Id, "8205", "Summit")]);
        var inputs = Inputs(user, catalog);

        // Act
        var data = await inputs.ReadAsync(default);

        // Assert
        Assert.False(data.Enabled);
        Assert.Equal([new TrafficSource(Provider.Id, "Camera catalog", false)], data.Sources);
        Assert.Equal(new TrafficCameraRow(1, Provider.Id, "8205", "Summit", false) { SourceName = "Camera catalog" },
            Assert.Single(data.Cameras));
        await choices.Received(1).IsEnabledAsync(Provider.Id, Arg.Any<CancellationToken>());
        Assert.DoesNotContain(catalog.ReceivedCalls(), call => call.GetMethodInfo().Name is
            nameof(ITrafficCameraCatalog.SearchAsync) or nameof(ITrafficCameraCatalog.FindAsync)
            or nameof(ITrafficCameraCatalog.ListGroupsAsync) or nameof(ITrafficCameraCatalog.ListGroupAsync)
            or nameof(ITrafficCameraCatalog.ListLocatedAsync));
    }

    [Theory]
    [InlineData("search")]
    [InlineData("located")]
    [InlineData("nearby")]
    public async Task UntilTheOwnerEnablesTheProviderCameraLookupsAreDisabledWithoutReadingPlacesOrTheCatalog(string lookup)
    {
        // Arrange
        var (user, _, _) = User();
        var catalog = Catalog();
        var weather = Weather(user, Place(1, "Home", 0, 0));
        var inputs = Inputs(user, catalog);
        Func<Task> read = lookup switch
        {
            "search" => () => inputs.SearchAsync("I-90", default),
            "located" => () => inputs.ListLocatedAsync(default),
            _ => () => inputs.ListNearbyAsync(default),
        };

        // Act
        var failure = await Record.ExceptionAsync(read);

        // Assert
        Assert.IsType<ProviderDisabledException>(failure);
        await weather.DidNotReceiveWithAnyArgs().ListAsync(default);
        await catalog.DidNotReceiveWithAnyArgs().ListLocatedAsync(default!, default);
    }

    [Fact]
    public async Task NearbyUsesTheOwnersLocationsAndOnlyReturnsTheClosestTenWithinTwentyFiveKilometers()
    {
        // Arrange
        var (user, _, choices) = User();
        choices.IsEnabledAsync(Provider.Id, Arg.Any<CancellationToken>()).Returns(true);
        var catalog = Catalog();
        Weather(user, Place(1, "Home", 0, 0), Place(2, "Work", 0, 1), Place(3, "Away", 42, 30));
        catalog.ListLocatedAsync(user, Arg.Any<CancellationToken>()).Returns([
            Camera("outside", 0.2249), Camera("inside", 0.2248), Camera("nearest", -0.05), new("unlocated", "No coordinates"),
            .. Enumerable.Range(1, 11).Reverse().Select(index => Camera($"work-{index}", 1 + index * 0.001)),
        ]);
        var inputs = Inputs(user, catalog);

        // Act
        var nearby = (await inputs.ListNearbyAsync(default)).Items;

        // Assert
        Assert.Equal(["Home", "Work", "Away"], nearby.Select(place => place.Name));
        Assert.Equal(["nearest", "inside"], nearby[0].Cameras.Select(entry => entry.Camera.CameraId));
        Assert.All(nearby[0].Cameras, entry => Assert.Equal(Provider.Id, entry.Camera.Source));
        Assert.InRange(nearby[0].Cameras[1].DistanceKm, 24.99, 25);
        Assert.Equal(Enumerable.Range(1, 10).Select(index => $"work-{index}"),
            nearby[1].Cameras.Select(entry => entry.Camera.CameraId));
        Assert.Empty(nearby[2].Cameras);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NearbyDoesNotReadTheCatalogWithoutSavedPlaces(bool hasPlacesFeature)
    {
        // Arrange
        var (user, _, choices) = User();
        choices.IsEnabledAsync(Provider.Id, Arg.Any<CancellationToken>()).Returns(true);
        var catalog = Catalog();
        if (hasPlacesFeature)
        {
            Weather(user);
        }
        var inputs = Inputs(user, catalog);

        // Act
        var nearby = await inputs.ListNearbyAsync(default);

        // Assert
        Assert.Empty(nearby.Items);
        await catalog.DidNotReceiveWithAnyArgs().ListLocatedAsync(default!, default);
    }

    [Fact]
    public async Task OnlyCamerasTheirEnabledCatalogNoLongerListsAreMarkedAndUnregisteredSourcesAreUnavailable()
    {
        // Arrange
        var (user, cameras, choices) = User();
        choices.IsEnabledAsync(Provider.Id, Arg.Any<CancellationToken>()).Returns(true);
        var catalog = Catalog();
        var other = Catalog(Other);
        catalog.IsListedInCache("8205").Returns(true);
        catalog.IsListedInCache("1234").Returns(false);
        other.IsListedInCache("1234").Returns(false);
        cameras.ListAsync(default).Returns([
            new SavedTrafficCamera(1, Provider.Id, "8205", "Summit"),
            new SavedTrafficCamera(2, Provider.Id, "1234", "Retired"),
            new SavedTrafficCamera(3, Other.Id, "1234", "Across the border"),
            new SavedTrafficCamera(4, "retired-source", "1234", "Elsewhere"),
        ]);
        var inputs = Inputs(user, catalog, other);

        // Act
        var data = await inputs.ReadAsync(default);

        // Assert
        Assert.True(data.Enabled);
        Assert.Equal([new(Provider.Id, Provider.DisplayName, true), new(Other.Id, Other.DisplayName, false)], data.Sources);
        Assert.Equal([
            new(1, Provider.Id, "8205", "Summit", false) { SourceName = Provider.DisplayName },
            new(2, Provider.Id, "1234", "Retired", true) { SourceName = Provider.DisplayName },
            new(3, Other.Id, "1234", "Across the border", false) { SourceName = Other.DisplayName },
            new TrafficCameraRow(4, "retired-source", "1234", "Elsewhere", false),
        ], data.Cameras);
        await catalog.DidNotReceiveWithAnyArgs().FindAsync(default!, default!, default);
    }

    [Fact]
    public async Task SearchCombinesEveryEnabledCatalogAndSkipsTheOthers()
    {
        // Arrange
        var (user, _, choices) = User();
        choices.IsEnabledAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        choices.IsEnabledAsync("off", Arg.Any<CancellationToken>()).Returns(false);
        var catalog = Catalog();
        var other = Catalog(Other);
        var off = Catalog(new("off", "Turned off"));
        catalog.SearchAsync(user, "I-5", Arg.Any<CancellationToken>()).Returns([new TrafficCameraListing("5", "I-5 at Seattle")]);
        other.SearchAsync(user, "I-5", Arg.Any<CancellationToken>()).Returns([new TrafficCameraListing("5", "I-5 at Portland")]);
        var inputs = Inputs(user, catalog, other, off);

        // Act
        var results = await inputs.SearchAsync("I-5", default);

        // Assert
        Assert.Equal([new("5", "I-5 at Seattle") { Source = Provider.Id }, new TrafficCameraListing("5", "I-5 at Portland") { Source = Other.Id }],
            results.Items);
        Assert.Empty(results.Unavailable);
        await off.DidNotReceiveWithAnyArgs().SearchAsync(default!, default!, default);
    }

    [Fact]
    public async Task OneFailingCatalogDoesNotBlockTheOthersSearchResults()
    {
        // Arrange
        var (_, _, inputs) = OneFailingCatalog();

        // Act
        var results = await inputs.SearchAsync("pass", default);

        // Assert
        Assert.Equal(["1"], results.Items.Select(camera => camera.CameraId));
        Assert.Equal([Other.DisplayName], results.Unavailable);
    }

    [Fact]
    public async Task OneFailingCatalogDoesNotBlockTheOthersNearbyCameras()
    {
        // Arrange
        var (_, _, inputs) = OneFailingCatalog();

        // Act
        var nearby = await inputs.ListNearbyAsync(default);

        // Assert
        Assert.Equal(["near"], Assert.Single(nearby.Items).Cameras.Select(entry => entry.Camera.CameraId));
        Assert.Equal([Other.DisplayName], nearby.Unavailable);
    }

    [Fact]
    public async Task SearchFailsWhenEveryCatalogFails()
    {
        // Arrange
        var (user, catalog, inputs) = OneFailingCatalog();
        catalog.SearchAsync(user, "pass", Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<TrafficCameraListing>>(_ => throw new TrafficCatalogUnavailableException());

        // Act & Assert
        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => inputs.SearchAsync("pass", default));
    }

    [Fact]
    public async Task RouteGroupsStaySourceScopedAndLabeledWhenSeveralSourcesListThem()
    {
        // Arrange
        var (_, _, inputs) = RouteSources(otherBrowses: true);

        // Act
        var groups = (await inputs.ListGroupsAsync(default)).Items;

        // Assert
        Assert.Equal([new($"{Provider.Id}:i-5", "I-5 · Camera catalog", 2), new TrafficCameraGroup($"{Other.Id}:i-5", "I-5 · Other cameras", 2)],
            groups);
    }

    [Fact]
    public async Task ASourceScopedGroupListsOnlyThatSourcesCameras()
    {
        // Arrange
        var (_, catalog, inputs) = RouteSources(otherBrowses: true);

        // Act
        var cameras = await inputs.ListGroupAsync($"{Other.Id}:i-5", default);

        // Assert
        Assert.Equal([new TrafficCameraListing("1", "I-5 at Portland") { Source = Other.Id }], cameras);
        await catalog.DidNotReceiveWithAnyArgs().ListGroupAsync(default!, default!, default);
    }

    [Theory]
    [InlineData("i-5")]
    [InlineData("unknown:i-5")]
    public async Task AnUnscopedOrUnknownGroupListsNoCameras(string groupId)
    {
        // Arrange
        var (_, catalog, inputs) = RouteSources(otherBrowses: true);

        // Act
        var cameras = await inputs.ListGroupAsync(groupId, default);

        // Assert
        Assert.Empty(cameras);
        await catalog.DidNotReceiveWithAnyArgs().ListGroupAsync(default!, default!, default);
    }

    [Fact]
    public async Task RouteGroupsFromASingleBrowsableSourceAreNotLabeled()
    {
        // Arrange
        var (_, _, inputs) = RouteSources(otherBrowses: false);

        // Act
        var groups = (await inputs.ListGroupsAsync(default)).Items;

        // Assert
        Assert.Equal([new TrafficCameraGroup($"{Provider.Id}:i-5", "I-5", 2)], groups);
    }

    [Fact]
    public async Task AddsUseTheSourceOfTheChosenCamera()
    {
        // Arrange
        var (user, cameras, choices) = User();
        choices.IsEnabledAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        var inputs = Inputs(user, Catalog(), Catalog(Other));
        var camera = new TrafficCameraListing("9000", "Bridge");
        cameras.AddAsync(Other.Id, camera, default).Returns((AddTrafficCameraResult.Added, 7L));

        // Act
        var result = await inputs.AddAsync(camera with { Source = Other.Id }, default);

        // Assert
        Assert.Equal((AddTrafficCameraResult.Added, 7L), result);
    }

    [Fact]
    public async Task AddingACameraFromAnUnregisteredSourceFails()
    {
        // Arrange
        var (user, _, choices) = User();
        choices.IsEnabledAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        var inputs = Inputs(user, Catalog(), Catalog(Other));
        var camera = new TrafficCameraListing("9000", "Bridge");

        // Act & Assert
        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => inputs.AddAsync(camera with { Source = "retired" }, default));
    }

    [Fact]
    public async Task WithoutACatalogTheTabIsOff()
    {
        // Arrange
        var (user, cameras, _) = User();
        cameras.ListAsync(default).Returns([]);
        var inputs = Inputs(user);

        // Act
        var data = await inputs.ReadAsync(default);

        // Assert
        Assert.Equal((0, false), (data.Sources.Count, data.Enabled));
    }

    [Fact]
    public async Task WithoutACatalogSearchIsUnavailable()
    {
        // Arrange
        var (user, _, _) = User();
        var inputs = Inputs(user);

        // Act & Assert
        await Assert.ThrowsAsync<TrafficCatalogUnavailableException>(() => inputs.SearchAsync("I-90", default));
    }

    [Fact]
    public async Task ThePaneReadsNoSnapshotUntilTheOwnerEnablesTheProvider()
    {
        // Arrange
        var (user, cameras, _) = User();
        cameras.ListAsync(default).Returns([new SavedTrafficCamera(1, Provider.Id, "8205", "Summit")]);
        var snapshots = Snapshots();
        var inputs = PaneInputs(user, snapshots);

        // Act
        var data = await inputs.ReadAsync(default);

        // Assert
        Assert.Equal([new TrafficSource(Provider.Id, "Camera catalog", false)], data.Sources);
        Assert.False(data.Enabled);
        Assert.Empty(data.Cameras);
        await snapshots.DidNotReceiveWithAnyArgs().ReadAsync(default!, default!, default);
    }

    [Fact]
    public async Task ThePaneRoutesEachSavedCameraToItsSourcesReaderAndCreditInSavedOrder()
    {
        // Arrange
        var (user, cameras, choices) = User();
        choices.IsEnabledAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        choices.IsEnabledAsync("off", Arg.Any<CancellationToken>()).Returns(false);
        cameras.ListAsync(default).Returns([
            new SavedTrafficCamera(2, Provider.Id, "9000", "Bridge"),
            new SavedTrafficCamera(1, Provider.Id, "8205", "Summit"),
            new SavedTrafficCamera(3, Other.Id, "8205", "Across the border"),
            new SavedTrafficCamera(4, "retired", "8205", "Elsewhere"),
            new SavedTrafficCamera(5, "off", "8205", "Hidden"),
        ]);
        var snapshots = Snapshots();
        var other = Snapshots(Other);
        var off = Snapshots(new("off", "Turned off"));
        var bridge = new TrafficSnapshot(TrafficSnapshotState.Available, "/images/bridge", null);
        var border = new TrafficSnapshot(TrafficSnapshotState.Available, "/images/border", null);
        snapshots.ReadAsync(user, "9000", Arg.Any<CancellationToken>()).Returns(bridge);
        snapshots.ReadAsync(user, "8205", Arg.Any<CancellationToken>())
            .Returns<TrafficSnapshot>(_ => throw new ProviderDisabledException(Provider.DisplayName));
        other.ReadAsync(user, "8205", Arg.Any<CancellationToken>()).Returns(border);
        var inputs = PaneInputs(user, snapshots, other, off);

        // Act
        var data = await inputs.ReadAsync(default);

        // Assert
        Assert.True(data.Enabled);
        Assert.Equal([false], data.Sources.Where(source => source.Id == "off").Select(source => source.Enabled));
        Assert.Equal([
            new(2, "Bridge", bridge) { SourceName = Provider.DisplayName, Credit = snapshots.Credit },
            new(1, "Summit", TrafficSnapshot.Unavailable) { SourceName = Provider.DisplayName, Credit = snapshots.Credit },
            new(3, "Across the border", border) { SourceName = Other.DisplayName, Credit = other.Credit },
            new TrafficCameraSnapshot(4, "Elsewhere", TrafficSnapshot.Unavailable),
        ], data.Cameras);
        await snapshots.Received(2).ReadAsync(user, Arg.Any<string>(), Arg.Any<CancellationToken>());
        await other.Received(1).ReadAsync(user, Arg.Any<string>(), Arg.Any<CancellationToken>());
        await off.DidNotReceiveWithAnyArgs().ReadAsync(default!, default!, default);
    }

    private static (ITayOsUser User, ITrafficCameraCatalog Catalog, ITrafficSettingsInputs Inputs) OneFailingCatalog()
    {
        var (user, _, choices) = User();
        choices.IsEnabledAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        var catalog = Catalog();
        var other = Catalog(Other);
        catalog.SearchAsync(user, "pass", Arg.Any<CancellationToken>()).Returns([new TrafficCameraListing("1", "Pass")]);
        other.SearchAsync(user, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<TrafficCameraListing>>(_ => throw new TrafficCatalogUnavailableException());
        other.ListLocatedAsync(user, Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<TrafficCameraListing>>(_ => throw new TrafficCatalogUnavailableException());
        catalog.ListLocatedAsync(user, Arg.Any<CancellationToken>()).Returns([Camera("near", 0.01)]);
        Weather(user, Place(1, "Home", 0, 0));
        return (user, catalog, Inputs(user, catalog, other));
    }

    private static (ITayOsUser User, ITrafficCameraCatalog Catalog, ITrafficSettingsInputs Inputs) RouteSources(bool otherBrowses)
    {
        var (user, _, choices) = User();
        choices.IsEnabledAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        var catalog = Catalog();
        var other = Catalog(Other);
        foreach (var source in new[] { catalog, other })
        {
            source.SupportsBrowsing.Returns(true);
            source.ListGroupsAsync(user, Arg.Any<CancellationToken>()).Returns([new TrafficCameraGroup("i-5", "I-5", 2)]);
        }
        other.SupportsBrowsing.Returns(otherBrowses);
        catalog.ListGroupAsync(user, "i-5", Arg.Any<CancellationToken>()).Returns([new TrafficCameraListing("1", "I-5 at Seattle")]);
        other.ListGroupAsync(user, "i-5", Arg.Any<CancellationToken>()).Returns([new TrafficCameraListing("1", "I-5 at Portland")]);
        return (user, catalog, Inputs(user, catalog, other));
    }

    private static TrafficCameraListing Camera(string id, double longitude) => new(id, id) { Location = new(0, longitude) };

    private static ITrafficSnapshotReader Snapshots(IntegrationProvider? provider = null)
    {
        provider ??= Provider;
        var snapshots = Substitute.For<ITrafficSnapshotReader>();
        snapshots.Provider.Returns(provider);
        snapshots.Credit.Returns(new TrafficImageCredit($"Images from {provider.DisplayName}", new($"https://{provider.Id}.example/cameras")));
        return snapshots;
    }

    private static ITrafficPaneInputs PaneInputs(ITayOsUser user, params ITrafficSnapshotReader[] readers)
    {
        var services = new ServiceCollection();
        foreach (var reader in readers)
            services.AddSingleton(reader);
        TrafficPaneSource.Attach(user, services.BuildServiceProvider());
        return user.Features.GetRequiredFeature<ITrafficPaneInputs>();
    }

    private static ITrafficCameraCatalog Catalog(IntegrationProvider? provider = null)
    {
        var catalog = Substitute.For<ITrafficCameraCatalog>();
        catalog.Provider.Returns(provider ?? Provider);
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

    private static ITrafficSettingsInputs Inputs(ITayOsUser user, params ITrafficCameraCatalog[] catalogs)
    {
        var services = new ServiceCollection();
        foreach (var catalog in catalogs)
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
