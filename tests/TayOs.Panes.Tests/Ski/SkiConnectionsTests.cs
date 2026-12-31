using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Ski;
using TayOs.Mountains;
using Xunit;

namespace TayOs.Panes.Tests.Ski;

[Trait("Category", "Unit")]
public sealed class SkiConnectionsTests
{
    private static readonly SavedSkiResort Stevens = new(15, "Stevens Pass", 47.74, -121.09, 1241, new("https://www.stevenspass.com/"));
    private static readonly SavedSkiResort Crystal = new(2, "Crystal Mountain", 46.93, -121.47, null, null);

    [Fact]
    public async Task RowsKeepSavedOrderWithTheConditionsSiteWithoutSearching()
    {
        // Arrange
        using var services = new ServiceCollection().BuildServiceProvider();
        var user = new TestCurrentUser(Guid.NewGuid(), services);
        var settings = Substitute.For<ISkiSettingsInputs>();
        user.Features.Set(settings);
        settings.ListAsync(CancellationToken.None).Returns([Stevens, Crystal]);

        // Act
        var group = await new SkiConnections().ReadAsync(user, new([], null, default, default), CancellationToken.None);

        // Assert
        Assert.Equal(["15", "2"], group.Rows.Select(row => row.Id));
        Assert.Equal(["Stevens Pass", "Crystal Mountain"], group.Rows.Select(row => row.Title));
        Assert.Equal(["www.stevenspass.com", "Saved resort"], group.Rows.Select(row => row.Subtitle));
        Assert.All(group.Rows, row => Assert.Null(row.Attention));
        Assert.Equal("2 saved", group.CountLabel);
        Assert.Single(settings.ReceivedCalls());
    }

    [Fact]
    public async Task RowDetailShowsOnlyTheSelectedResortWithoutSearch()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var settings = Substitute.For<ISkiSettingsInputs>();
        settings.ListAsync(Arg.Any<CancellationToken>()).Returns([Stevens, Crystal]);
        await using var bunit = CreateContext(owner, settings);

        // Act
        var detail = RenderDetail(bunit, owner, new SkiConnections().RowDetail("15"));

        // Assert
        Assert.Contains("Stevens Pass", detail.Markup);
        Assert.DoesNotContain("Crystal Mountain", detail.Markup);
        Assert.Empty(detail.FindAll("#ski-query"));
    }

    [Fact]
    public async Task RenamingFromRowDetailWritesOnlyTheSelectedResort()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var settings = Substitute.For<ISkiSettingsInputs>();
        settings.ListAsync(Arg.Any<CancellationToken>()).Returns([Stevens, Crystal]);
        settings.RenameAsync(15, "Stevens", Arg.Any<CancellationToken>()).Returns(true);
        await using var bunit = CreateContext(owner, settings);
        var detail = RenderDetail(bunit, owner, new SkiConnections().RowDetail("15"));
        await detail.Find("button[aria-label='Rename Stevens Pass']").ClickAsync(new());
        await detail.Find("#ski-rename-name").InputAsync("Stevens");

        // Act
        await detail.FindAll("form").Single(form => form.QuerySelector("#ski-rename-name") is not null).SubmitAsync();

        // Assert
        await settings.Received(1).RenameAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await settings.Received().RenameAsync(15, "Stevens", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RemovingFromRowDetailWritesOnlyTheSelectedResort()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var settings = Substitute.For<ISkiSettingsInputs>();
        settings.ListAsync(Arg.Any<CancellationToken>()).Returns([Stevens, Crystal]);
        settings.RemoveAsync(15, Arg.Any<CancellationToken>()).Returns(true);
        await using var bunit = CreateContext(owner, settings);
        var detail = RenderDetail(bunit, owner, new SkiConnections().RowDetail("15"));

        // Act
        await detail.Find("button[aria-label='Remove Stevens Pass']").ClickAsync(new());

        // Assert
        await settings.Received(1).RemoveAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
        await settings.Received().RemoveAsync(15, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AddDetailSearchesWithoutListingSavedResorts()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var settings = Substitute.For<ISkiSettingsInputs>();
        settings.ListAsync(Arg.Any<CancellationToken>()).Returns([Stevens]);
        await using var bunit = CreateContext(owner, settings);

        // Act
        var detail = RenderDetail(bunit, owner, new SkiConnections().AddAction.Controls);

        // Assert
        Assert.NotNull(detail.Find("#ski-query"));
        Assert.DoesNotContain("Stevens Pass", detail.Markup);
    }

    private static BunitContext CreateContext(Guid owner, ISkiSettingsInputs settings)
    {
        var bunit = new BunitContext();
        bunit.JSInterop.Mode = JSRuntimeMode.Loose;
        settings.ReadSearchAsync(Arg.Any<CancellationToken>()).Returns(new SkiPlaceSearchStatus("Open-Meteo", true));
        bunit.Services.AddLogging().AddSingleton(settings).AddSingleton(Substitute.For<IPaneFailures>())
            .AddSingleton(new PaneRoutes([new TayOs.Components.Panes.Settings.ConnectionsPaneView()]));
        bunit.AddCurrentUser(owner);
        return bunit;
    }

    private static IRenderedComponent<DetailHost> RenderDetail(BunitContext bunit, Guid owner, IReadOnlyList<PaneControl> controls) =>
        bunit.Render<DetailHost>(parameters => parameters
            .Add(host => host.Title, "Connection")
            .Add(host => host.Context, new PaneViewContext([], null, default, default, OwnerId: owner))
            .Add(host => host.Controls, controls));

    public sealed class DetailHost : ControlPane
    {
        [Parameter] public IReadOnlyList<PaneControl> Controls { get; set; } = [];
        protected override IEnumerable<PaneControl> DescribeControls() => Controls;
    }
}
