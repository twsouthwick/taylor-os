using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Traffic;
using Xunit;

namespace TayOs.Panes.Tests.Traffic;

[Trait("Category", "Unit")]
public sealed class TrafficConnectionsTests
{
    [Fact]
    public async Task SelectedDetailReusesTheOwnerRemovalControlForOnlyThatCamera()
    {
        // Arrange
        var owner = Guid.NewGuid();
        await using var bunit = CreateDetailContext(owner, out var settings);

        // Act
        var detail = RenderDetail(bunit, owner);

        // Assert
        Assert.Contains("At the bridge", detail.Markup);
        Assert.DoesNotContain("At the junction", detail.Markup);
        Assert.Empty(detail.FindAll("#traffic-query"));
        await settings.DidNotReceiveWithAnyArgs().ListNearbyAsync(default);
        await settings.DidNotReceiveWithAnyArgs().ListLocatedAsync(default);
    }

    [Fact]
    public async Task RemovingTheSelectedCameraUsesItsSavedId()
    {
        // Arrange
        var owner = Guid.NewGuid();
        await using var bunit = CreateDetailContext(owner, out var settings);
        settings.RemoveAsync(15, Arg.Any<CancellationToken>()).Returns(true);
        var detail = RenderDetail(bunit, owner);

        // Act
        await detail.Find("button[aria-label='Remove At the bridge']").ClickAsync(new());

        // Assert
        await settings.Received(1).RemoveAsync(15, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UsesSavedCameraOrderAndFlagsUnlistedOrUnavailableCamerasWithoutSearching()
    {
        // Arrange
        using var services = new ServiceCollection().BuildServiceProvider();
        var user = new TestCurrentUser(Guid.NewGuid(), services);
        var settings = Substitute.For<ITrafficSettingsInputs>();
        user.Features.Set(settings);
        settings.ReadAsync(CancellationToken.None).Returns(new TrafficSettingsData(Sources,
        [
            Row(15, "vendor-1", "At the bridge", false),
            Row(2, "vendor-2", "At the junction", true),
            Row(7, "vendor-3", "At the tunnel", false),
            new(9, "retired", "vendor-4", "At the pass", false),
        ]));

        // Act
        var rows = (await new TrafficConnections().ReadAsync(user, new([], null, default, default), CancellationToken.None)).Rows;

        // Assert
        Assert.Equal(["15", "2", "7", "9"], rows.Select(row => row.Id));
        Assert.Equal("At the bridge", rows[0].Title);
        Assert.Equal("Fixture catalog", rows[0].Subtitle);
        Assert.Null(rows[0].Attention);
        Assert.Equal("No longer listed by Fixture catalog", rows[1].Attention?.Label);
        Assert.Null(rows[2].Attention);
        Assert.Equal(("Saved camera", "Source unavailable"), (rows[3].Subtitle, rows[3].Attention?.Label));
        Assert.Single(settings.ReceivedCalls());
    }

    private static BunitContext CreateDetailContext(Guid owner, out ITrafficSettingsInputs settings)
    {
        var bunit = new BunitContext();
        bunit.JSInterop.Mode = JSRuntimeMode.Loose;
        settings = Substitute.For<ITrafficSettingsInputs>();
        settings.ReadAsync(Arg.Any<CancellationToken>()).Returns(new TrafficSettingsData(Sources,
            [Row(15, "vendor-1", "At the bridge", false), Row(2, "vendor-2", "At the junction", false)]));
        bunit.Services.AddLogging().AddSingleton(settings).AddSingleton(Substitute.For<IPaneFailures>());
        bunit.AddCurrentUser(owner);
        return bunit;
    }

    private static IRenderedComponent<DetailHost> RenderDetail(BunitContext bunit, Guid owner) =>
        bunit.Render<DetailHost>(parameters => parameters
            .Add(host => host.Title, "Connection")
            .Add(host => host.Context, new PaneViewContext([], null, default, default, OwnerId: owner))
            .Add(host => host.Controls, new TrafficConnections().RowDetail("15")));

    private static readonly TrafficSource[] Sources = [new("fixture", "Fixture catalog", true)];

    private static TrafficCameraRow Row(long id, string cameraId, string name, bool noLongerListed) =>
        new(id, "fixture", cameraId, name, noLongerListed) { SourceName = "Fixture catalog" };

    public sealed class DetailHost : ControlPane
    {
        [Parameter] public IReadOnlyList<PaneControl> Controls { get; set; } = [];
        protected override IEnumerable<PaneControl> DescribeControls() => Controls;
    }
}
