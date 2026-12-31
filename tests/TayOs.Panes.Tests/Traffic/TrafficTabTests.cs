using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Traffic;
using TayOs.Services;
using TayOs.Traffic;
using Xunit;

namespace TayOs.Panes.Tests.Traffic;

[Trait("Category", "Unit")]
public sealed class TrafficTabTests
{
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-26T08:00:00Z");
    private static readonly TrafficImageCredit Credit =
        new("Camera image provided by WSDOT", new("https://wsdot.com/travel/real-time/traffic-cameras.aspx"));

    [Fact]
    public async Task ShowsEachSavedCameraInOrderWithItsSnapshotAgeAndAttribution()
    {
        // Arrange
        var inputs = new TrafficInputsFake();
        inputs.Cameras.AddRange([
            new(1, "I-90 at MP 52: Snoqualmie Summit", Available("/traffic/cameras/images/a", Now.AddMinutes(-2))),
            new(2, "SR 520 @ MP 0.07: I-5 Interchange", Available("/traffic/cameras/images/b", Now.AddSeconds(-20))),
        ]);
        await using var context = CreateContext(inputs);

        // Act
        var tab = context.Render<TrafficTab>();

        // Assert
        Assert.Equal(["I-90 at MP 52: Snoqualmie Summit", "SR 520 @ MP 0.07: I-5 Interchange"],
            tab.FindAll(".traffic-camera h3").Select(heading => heading.TextContent.Trim()));
        var images = tab.FindAll(".traffic-camera img");
        Assert.Equal(["/traffic/cameras/images/a", "/traffic/cameras/images/b"], images.Select(image => image.GetAttribute("src")));
        Assert.Equal("Traffic camera snapshot: I-90 at MP 52: Snoqualmie Summit", images[0].GetAttribute("alt"));
        Assert.Equal(["Captured 2 min ago", "Captured just now"],
            tab.FindAll(".traffic-camera__age time").Select(time => time.TextContent.Trim()));
        Assert.Equal(2, tab.FindAll("[data-state=traffic-snapshot-current]").Count);
        var credits = tab.FindAll(".traffic-camera__credit a");
        Assert.Equal(2, credits.Count);
        Assert.All(credits, credit =>
        {
            Assert.Equal("Camera image provided by WSDOT", credit.TextContent.Trim());
            Assert.Equal("https://wsdot.com/travel/real-time/traffic-cameras.aspx", credit.GetAttribute("href"));
        });
        Assert.Empty(tab.FindAll("video"));
    }

    [Fact]
    public async Task EachCameraShowsItsOwnSourcesCreditAndOffOrRetiredSourcesAreNoted()
    {
        // Arrange
        var inputs = new TrafficInputsFake();
        inputs.OtherSources.AddRange([new("fixture", "Fixture cams", true), new("off", "Paused cams", false)]);
        var fixtureCredit = new TrafficImageCredit("Images from Fixture cams", new("https://fixture.example/cameras"));
        inputs.Cameras.AddRange([
            new(1, "Summit", Available("/traffic/cameras/images/a", Now)),
            new(2, "Border", TrafficSnapshot.NotListed) { SourceName = "Fixture cams", Credit = fixtureCredit },
            new(3, "Retired", TrafficSnapshot.Unavailable) { SourceName = null, Credit = null },
        ]);
        await using var context = CreateContext(inputs);

        // Act
        var tab = context.Render<TrafficTab>();

        // Assert
        Assert.Contains("The Paused cams camera service isn't available on this server",
            tab.Find("[data-state=traffic-source-off-off]").TextContent);
        var cards = tab.FindAll(".traffic-camera");
        Assert.Equal("Camera image provided by WSDOT", cards[0].QuerySelector(".traffic-camera__credit a")!.TextContent.Trim());
        Assert.Equal("https://fixture.example/cameras", cards[1].QuerySelector(".traffic-camera__credit a")!.GetAttribute("href"));
        Assert.Equal("Fixture cams", cards[1].QuerySelector(".traffic-camera__source")!.TextContent);
        Assert.Contains("No longer listed by Fixture cams.", cards[1].TextContent);
        Assert.Null(cards[2].QuerySelector(".traffic-camera__credit"));
        Assert.Contains("This camera's source is no longer available.", cards[2].QuerySelector("[data-state=traffic-snapshot-no-source]")!.TextContent);
    }

    [Theory]
    [InlineData(600, false)]
    [InlineData(601, true)]
    public async Task ASnapshotIsStaleOnlyAfterTenMinutes(int ageSeconds, bool stale)
    {
        // Arrange
        var inputs = new TrafficInputsFake();
        inputs.Cameras.Add(new(1, "Summit", Available("/traffic/cameras/images/a", Now.AddSeconds(-ageSeconds))));
        await using var context = CreateContext(inputs);

        // Act
        var tab = context.Render<TrafficTab>();

        // Assert
        var figure = tab.Find(".traffic-camera__snapshot");
        Assert.Equal(stale ? "traffic-snapshot-stale" : "traffic-snapshot-current", figure.GetAttribute("data-state"));
        Assert.Contains("Captured 10 min ago", figure.TextContent);
        Assert.Equal(stale, figure.TextContent.Contains("Stale"));
        Assert.Equal(stale, figure.TextContent.Contains("This snapshot may be out of date."));
        Assert.Single(tab.FindAll(".traffic-camera img"));
    }

    [Fact]
    public async Task AnUnknownCaptureTimeIsStaleButStillShowsTheImage()
    {
        // Arrange
        var inputs = new TrafficInputsFake();
        inputs.Cameras.Add(new(1, "Summit", Available("/traffic/cameras/images/a", null)));
        await using var context = CreateContext(inputs);

        // Act
        var tab = context.Render<TrafficTab>();

        // Assert
        var figure = tab.Find("[data-state=traffic-snapshot-stale]");
        Assert.Contains("Capture time unknown", figure.TextContent);
        Assert.Contains("Stale", figure.TextContent);
        Assert.NotNull(figure.QuerySelector("img"));
    }

    [Fact]
    public async Task UnavailableAndDelistedSnapshotsRenderNoImageButKeepTheAttributionLink()
    {
        // Arrange
        var inputs = new TrafficInputsFake();
        inputs.Cameras.AddRange([new(1, "Summit", TrafficSnapshot.Unavailable), new(2, "Old camera", TrafficSnapshot.NotListed)]);
        await using var context = CreateContext(inputs);

        // Act
        var tab = context.Render<TrafficTab>();

        // Assert
        Assert.Empty(tab.FindAll("img"));
        Assert.Equal("Snapshot unavailable", tab.Find("[data-state=traffic-snapshot-unavailable]").TextContent.Trim());
        Assert.Contains("No longer listed by WSDOT", tab.Find("[data-state=traffic-snapshot-not-listed]").TextContent);
        Assert.Equal(2, tab.FindAll(".traffic-camera__credit a[href='https://wsdot.com/travel/real-time/traffic-cameras.aspx']").Count);
    }

    [Fact]
    public async Task AnImageThatFailsToLoadShowsUnavailable()
    {
        // Arrange
        var clock = new FakeTimeProvider(Now);
        var inputs = new TrafficInputsFake();
        inputs.Cameras.Add(new(1, "Summit", Available("/traffic/cameras/images/a", Now)));
        await using var context = CreateContext(inputs, clock);
        var tab = context.Render<TrafficTab>();

        // Act
        await FailImageAsync(tab);

        // Assert
        Assert.Empty(tab.FindAll("img"));
        Assert.NotNull(tab.Find("[data-state=traffic-snapshot-unavailable]"));
    }

    [Fact]
    public async Task RefreshLetsTheBrowserRetryTheSameCachedImageUrl()
    {
        // Arrange
        var clock = new FakeTimeProvider(Now);
        var inputs = new TrafficInputsFake();
        inputs.Cameras.Add(new(1, "Summit", Available("/traffic/cameras/images/a", Now)));
        await using var context = CreateContext(inputs, clock);
        var tab = context.Render<TrafficTab>();
        await FailImageAsync(tab);
        clock.Advance(TimeSpan.FromSeconds(5));

        // Act
        await tab.Find("button[aria-label='Refresh camera snapshots']").ClickAsync(new());

        // Assert
        Assert.Equal("/traffic/cameras/images/a", tab.Find(".traffic-camera img").GetAttribute("src"));
    }

    [Fact]
    public async Task WithNoSavedCamerasThePaneLinksToTrafficCamerasSettings()
    {
        // Arrange
        await using var context = CreateContext(new TrafficInputsFake());

        // Act
        var tab = context.Render<TrafficTab>();

        // Assert
        var empty = tab.Find("[data-state=traffic-empty]");
        Assert.Equal("./connections/traffic-cameras/add", empty.QuerySelector("a")!.GetAttribute("href"));
        Assert.Empty(tab.FindAll("img"));
        Assert.Empty(tab.FindAll("button[aria-label='Refresh camera snapshots']"));
    }

    [Theory]
    [InlineData("WSDOT", "The WSDOT camera service isn't available on this server.")]
    [InlineData(null, "No traffic camera provider is available.")]
    public async Task WhileTheProviderIsOffThePaneLinksToTrafficCamerasSettings(string? provider, string message)
    {
        // Arrange
        await using var context = CreateContext(new TrafficInputsFake { ProviderName = provider, Enabled = false });

        // Act
        var tab = context.Render<TrafficTab>();

        // Assert
        var off = tab.Find("[data-state=traffic-provider-off]");
        Assert.Contains(message, off.TextContent);
        Assert.Equal("./connections/traffic-cameras/add", off.QuerySelector("a")!.GetAttribute("href"));
        Assert.Empty(tab.FindAll("img"));
    }

    [Theory]
    [InlineData(119, false)]
    [InlineData(120, true)]
    public async Task SnapshotsRefreshAtTheTwoMinuteBoundary(int seconds, bool refreshes)
    {
        // Arrange
        var clock = new FakeTimeProvider(Now);
        var inputs = new TrafficInputsFake();
        inputs.Cameras.Add(new(1, "Summit", Available("/traffic/cameras/images/a", Now)));
        await using var context = CreateContext(inputs, clock);
        var tab = context.Render<TrafficTab>();
        inputs.Cameras[0] = new(1, "Summit", Available("/traffic/cameras/images/b", Now.AddMinutes(1)));

        // Act
        clock.Advance(TimeSpan.FromSeconds(seconds));

        // Assert
        if (refreshes)
        {
            tab.WaitForAssertion(() => Assert.Equal("/traffic/cameras/images/b", tab.Find(".traffic-camera img").GetAttribute("src")));
            Assert.Equal(2, inputs.Reads);
            Assert.Equal("Captured 1 min ago", tab.Find(".traffic-camera__age time").TextContent.Trim());
        }
        else
        {
            Assert.Equal(1, inputs.Reads);
            Assert.Equal("/traffic/cameras/images/a", tab.Find(".traffic-camera img").GetAttribute("src"));
        }
    }

    [Fact]
    public async Task RefreshButtonReadsSnapshotsOnDemand()
    {
        // Arrange
        var clock = new FakeTimeProvider(Now);
        var inputs = new TrafficInputsFake();
        inputs.Cameras.Add(new(1, "Summit", Available("/traffic/cameras/images/a", Now)));
        await using var context = CreateContext(inputs, clock);
        var tab = context.Render<TrafficTab>();
        clock.Advance(TimeSpan.FromSeconds(5));

        // Act
        await tab.Find("button[aria-label='Refresh camera snapshots']").ClickAsync(new());

        // Assert
        Assert.Equal(2, inputs.Reads);
    }

    [Fact]
    public async Task SavedCameraChangesReloadThePane()
    {
        // Arrange
        var inputs = new TrafficInputsFake();
        await using var context = CreateContext(inputs);
        var tab = context.Render<TrafficTab>();
        tab.WaitForElement("[data-state=traffic-empty]");
        inputs.Cameras.Add(new(1, "Summit", Available("/traffic/cameras/images/a", Now)));

        // Act
        context.Services.GetRequiredService<FakeOwnerChanges>().Publish(OwnerId, ITrafficCameras.Changed);

        // Assert
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll(".traffic-camera img")));
    }

    private static Task FailImageAsync(IRenderedComponent<TrafficTab> tab) =>
        tab.Find(".traffic-camera img").TriggerEventAsync("onerror", new Microsoft.AspNetCore.Components.Web.ErrorEventArgs());

    private static TrafficSnapshot Available(string url, DateTimeOffset? captured) =>
        new(TrafficSnapshotState.Available, url, captured);

    private static BunitContext CreateContext(TrafficInputsFake inputs, TimeProvider? clock = null)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var changes = new FakeOwnerChanges(OwnerId);
        context.Services.AddLogging().AddSingleton<ITrafficPaneInputs>(inputs)
            .AddSingleton(Failures())
            .AddSingleton(clock ?? new FakeTimeProvider(Now))
            .AddSingleton(new PaneRoutes([new TayOs.Components.Panes.Settings.ConnectionsPaneView()]))
            .AddSingleton(changes)
            .AddSingleton<IOwnerChanges>(changes);
        context.AddCurrentUser(OwnerId);
        return context;
    }

    private static IPaneFailures Failures()
    {
        var failures = Substitute.For<IPaneFailures>();
        failures.IsTransient(Arg.Any<Exception>()).Returns(call => call.Arg<Exception>() is TimeoutException);
        return failures;
    }

    private sealed class TrafficInputsFake : ITrafficPaneInputs
    {
        public string? ProviderName { get; init; } = "WSDOT";
        public bool Enabled { get; init; } = true;
        public List<TrafficCameraSnapshot> Cameras { get; } = [];
        public int Reads { get; private set; }

        public List<TrafficSource> OtherSources { get; } = [];

        public Task<TrafficPaneData> ReadAsync(CancellationToken ct)
        {
            Reads++;
            List<TrafficSource> sources = [.. OtherSources];
            if (ProviderName is { } name)
                sources.Insert(0, new("wsdot", name, Enabled));
            return Task.FromResult(Enabled
                ? new TrafficPaneData(sources, [.. Cameras.Select(camera => camera.SourceName is null && camera.Credit is null
                    && camera.Name != "Retired" ? camera with { SourceName = ProviderName, Credit = Credit } : camera)])
                : new TrafficPaneData(sources, []));
        }
    }
}
