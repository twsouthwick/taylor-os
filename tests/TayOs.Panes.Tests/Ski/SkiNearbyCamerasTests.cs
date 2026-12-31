using Bunit;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Settings;
using TayOs.Components.Panes.Ski;
using TayOs.Components.Panes.Traffic;
using TayOs.Mountains;
using TayOs.Traffic;
using Xunit;

namespace TayOs.Panes.Tests.Ski;

[Trait("Category", "Unit")]
public sealed class SkiNearbyCamerasTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 8, 0, 0, TimeSpan.Zero);
    private static readonly TrafficImageCredit Credit = new("Camera image provided by WSDOT", new("https://wsdot.example.test/"));

    [Fact]
    public async Task CamerasShowTheirSnapshotsDistanceAndCreditWithStaleAndUnavailableStates()
    {
        // Arrange
        var feature = new FakeNearby(new([
            Camera("summit", "I-90 Summit", 1.24, new(TrafficSnapshotState.Available, "/traffic/cameras/images/a", Now.AddMinutes(-3))),
            Camera("east", "I-90 East", 12.6, new(TrafficSnapshotState.Available, "/traffic/cameras/images/b", Now.AddMinutes(-15))
            {
                AdditionalCredit = "Image by Partner",
            }) with { Credit = Credit with { LicenseLink = new("https://license.example.test/") } },
            Camera("old", "US 2 Old", 20, TrafficSnapshot.Unavailable),
            Camera("other", "SR 207", 24, TrafficSnapshot.NotListed) with { Credit = null, SourceName = "ODOT" },
        ], 1, 0));
        await using var context = CreateContext();

        // Act
        var region = Render(context, feature, SkiElevationUnit.Metres);

        // Assert
        var cameras = region.FindAll(".ski-camera");
        Assert.Equal(["I-90 Summit", "I-90 East", "US 2 Old", "SR 207"],
            cameras.Select(camera => camera.QuerySelector(".ski-camera__name span")!.TextContent));
        Assert.Equal(["1.2 km away", "12.6 km away", "20.0 km away", "24.0 km away"],
            region.FindAll(".ski-camera__distance").Select(distance => distance.TextContent));

        var current = cameras[0].QuerySelector("figure")!;
        Assert.Equal("ski-camera-current", current.GetAttribute("data-state"));
        Assert.Equal("/traffic/cameras/images/a", current.QuerySelector("img")!.GetAttribute("src"));
        Assert.Equal("Traffic camera snapshot: I-90 Summit", current.QuerySelector("img")!.GetAttribute("alt"));
        Assert.Contains("Captured 3 min ago", current.TextContent);
        Assert.Equal("ski-camera-stale", cameras[1].QuerySelector("figure")!.GetAttribute("data-state"));
        Assert.Contains("Stale", cameras[1].TextContent);
        Assert.Equal("ski-camera-unavailable", cameras[2].QuerySelector("[data-state]")!.GetAttribute("data-state"));
        Assert.Equal("ski-camera-unavailable", cameras[3].QuerySelector("[data-state]")!.GetAttribute("data-state"));

        var credit = cameras[0].QuerySelector(".ski-camera__credit a")!;
        Assert.Equal(("Camera image provided by WSDOT", "https://wsdot.example.test/", "noopener noreferrer"),
            (credit.TextContent, credit.GetAttribute("href"), credit.GetAttribute("rel")));
        Assert.Equal(["Camera image provided by WSDOT", "License"],
            cameras[1].QuerySelectorAll(".ski-camera__credit a").Select(link => link.TextContent));
        Assert.Contains("Image by Partner", cameras[1].QuerySelector(".ski-camera__credit")!.TextContent);
        Assert.Equal("From ODOT", cameras[3].QuerySelector(".ski-camera__credit")!.TextContent.Trim());

        // Cameras can't be saved from the card; the only action opens the Traffic cameras connection.
        Assert.Empty(region.FindAll("button"));
        Assert.Equal("./connections/traffic-cameras/add", region.Find(".ski-cameras__settings a").GetAttribute("href"));
    }

    [Fact]
    public async Task AFailedImageFallsBackToUnavailable()
    {
        // Arrange
        var feature = new FakeNearby(new([
            Camera("summit", "I-90 Summit", 1, new(TrafficSnapshotState.Available, "/traffic/cameras/images/a", Now)),
        ], 1, 0));
        await using var context = CreateContext();
        var region = Render(context, feature, SkiElevationUnit.Metres);

        // Act
        region.Find("img").TriggerEvent("onerror", EventArgs.Empty);

        // Assert
        Assert.NotNull(region.Find("[data-state=ski-camera-unavailable]"));
    }

    [Fact]
    public async Task DistancesShowInMilesWhenElevationsShowInFeet()
    {
        // Arrange
        var feature = new FakeNearby(new([Camera("summit", "I-90 Summit", 12, TrafficSnapshot.Unavailable)], 1, 0));
        await using var context = CreateContext();

        // Act
        var region = Render(context, feature, SkiElevationUnit.Feet);

        // Assert
        Assert.Equal("7.5 mi away", region.Find(".ski-camera__distance").TextContent);
    }

    [Theory]
    [InlineData(0, 0, 0, "ski-cameras-no-sources", "Turn on a traffic camera source to see cameras near Stevens Pass.")]
    [InlineData(0, 2, 2, "ski-cameras-unavailable", "Nearby cameras are temporarily unavailable.")]
    [InlineData(0, 1, 0, "ski-cameras-empty", "No traffic cameras within 25 km.")]
    [InlineData(1, 2, 1, "ski-cameras-partial", "Some camera sources are temporarily unavailable.")]
    public async Task EachSourceStateHasItsMessageAndTheSettingsLink(int cameras, int enabled, int unavailable, string state,
        string message)
    {
        // Arrange
        var feature = new FakeNearby(new(
            [.. Enumerable.Range(0, cameras).Select(index => Camera($"c{index}", "Camera", 3, TrafficSnapshot.Unavailable))],
            enabled, unavailable));
        await using var context = CreateContext();

        // Act
        var region = Render(context, feature, SkiElevationUnit.Metres);

        // Assert
        Assert.Equal(message, region.Find($"[data-state={state}]").TextContent.Trim());
        Assert.Equal(cameras, region.FindAll(".ski-camera").Count);
        Assert.Equal("./connections/traffic-cameras/add", region.Find(".ski-cameras__settings a").GetAttribute("href"));
    }

    [Fact]
    public async Task WhileNearbyCamerasAreOffTheCardLinksToTurnThemOn()
    {
        // Arrange
        await using var context = CreateContext();
        var feature = new FakeNearby(NearbyTrafficCameraList.TurnedOff);

        // Act
        var region = Render(context, feature, SkiElevationUnit.Metres);

        // Assert
        Assert.Equal("Nearby traffic cameras are off.", region.Find("[data-state=ski-cameras-off]").TextContent.Trim());
        var link = region.Find(".ski-cameras__settings a");
        Assert.Equal(("Turn on nearby cameras", "./connections/traffic-cameras/add"), (link.TextContent, link.GetAttribute("href")));
        Assert.Empty(region.FindAll(".ski-camera"));
    }

    [Fact]
    public async Task SnapshotsAreReReadOnTheTrafficPaneSchedule()
    {
        // Arrange
        var feature = new FakeNearby(NearbyTrafficCameraList.NoSources);
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(clock);
        var region = Render(context, feature, SkiElevationUnit.Metres);
        var initialReads = feature.Reads;

        // Act
        clock.Advance(TrafficSnapshot.RefreshInterval);

        // Assert
        Assert.Equal(1, initialReads);
        region.WaitForAssertion(() => Assert.Equal(2, feature.Reads));
    }

    [Fact]
    public async Task SnapshotsStopRefreshingAfterTheCardIsDisposed()
    {
        // Arrange
        var feature = new FakeNearby(NearbyTrafficCameraList.NoSources);
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(clock);
        Render(context, feature, SkiElevationUnit.Metres);
        await context.DisposeComponentsAsync();
        var readsAtDisposal = feature.Reads;

        // Act
        clock.Advance(TrafficSnapshot.RefreshInterval * 3);

        // Assert
        Assert.Equal(readsAtDisposal, feature.Reads);
    }

    [Fact]
    public async Task AFailedReadOffersTryAgain()
    {
        // Arrange
        var feature = new FakeNearby(NearbyTrafficCameraList.NoSources) { Failure = new TimeoutException() };
        await using var context = CreateContext();

        // Act
        var region = Render(context, feature, SkiElevationUnit.Metres);

        // Assert
        Assert.Contains("temporarily unavailable", region.Find("[data-state=ski-cameras-unavailable]").TextContent);
        Assert.NotNull(region.Find(".ski-cameras__retry"));
    }

    [Fact]
    public async Task TryingAgainReadsTheRecoveredCameraSource()
    {
        // Arrange
        var feature = new FakeNearby(NearbyTrafficCameraList.NoSources) { Failure = new TimeoutException() };
        await using var context = CreateContext();
        var region = Render(context, feature, SkiElevationUnit.Metres);
        feature.Failure = null;

        // Act
        region.Find(".ski-cameras__retry").Click();

        // Assert
        Assert.NotNull(region.Find("[data-state=ski-cameras-no-sources]"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheRegionAppliesOnlyToResortsWithNearbyCameras(bool hasNearbyCameras)
    {
        // Arrange
        var region = new SkiNearbyCamerasRegion(ConnectionRoutes.Add(TrafficCamerasSection.SectionId));
        var resort = Resort();
        if (hasNearbyCameras)
            resort.Features.Set<INearbyTrafficCameras>(new FakeNearby(NearbyTrafficCameraList.NoSources));

        // Act
        var applies = region.Applies(resort);

        // Assert
        Assert.Equal(hasNearbyCameras, applies);
    }

    private static IRenderedComponent<Microsoft.AspNetCore.Components.IComponent> Render(BunitContext context,
        INearbyTrafficCameras feature, SkiElevationUnit unit)
    {
        var resort = Resort();
        resort.Features.Set(feature);
        var region = new SkiNearbyCamerasRegion(ConnectionRoutes.Add(TrafficCamerasSection.SectionId));
        return context.Render(region.Render(new(resort, unit)));
    }

    private static NearbyTrafficCamera Camera(string id, string name, double km, TrafficSnapshot snapshot) =>
        new("wsdot", "WSDOT", new(id, name), km, snapshot, Credit);

    private static TestResort Resort() =>
        new(1, "Stevens Pass", 47.7, -121.1, null, null, new FeatureCollection(), NullChangeToken.Singleton);

    private static BunitContext CreateContext(TimeProvider? clock = null)
    {
        var context = new BunitContext();
        var failures = Substitute.For<IPaneFailures>();
        failures.IsTransient(Arg.Any<Exception>()).Returns(call => call.Arg<Exception>() is TimeoutException);
        context.Services.AddLogging().AddSingleton(failures)
            .AddSingleton(clock ?? new FakeTimeProvider(Now))
            .AddSingleton(new PaneRoutes([new TayOs.Components.Panes.Settings.ConnectionsPaneView()]));
        return context;
    }

    private sealed record TestResort(long Id, string Name, double Latitude, double Longitude, double? Elevation, Uri? Link,
        IFeatureCollection Features, IChangeToken ChangeToken) : ISkiResort;

    private sealed class FakeNearby(NearbyTrafficCameraList list) : INearbyTrafficCameras
    {
        public int Reads { get; private set; }
        public Exception? Failure { get; set; }

        public Task<NearbyTrafficCameraList> ReadAsync(CancellationToken ct)
        {
            Reads++;
            return Failure is { } failure ? Task.FromException<NearbyTrafficCameraList>(failure) : Task.FromResult(list);
        }
    }
}
