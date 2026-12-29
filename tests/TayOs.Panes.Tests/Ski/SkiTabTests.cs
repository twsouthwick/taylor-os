using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Ski;
using TayOs.Mountains;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Ski;

[Trait("Category", "Unit")]
public sealed class SkiTabTests
{
    private static readonly Guid OwnerId = Guid.NewGuid();

    [Fact]
    public async Task WithoutResortsThePaneShowsAnEmptyStateThatOpensSettings()
    {
        await using var context = CreateContext(new SkiInputsFake());

        var tab = context.Render<SkiTab>();

        var empty = tab.Find("[data-state=ski-empty]");
        Assert.Contains("No ski resorts yet.", empty.TextContent);
        Assert.Equal("./settings/connections/ski-resorts/add", empty.QuerySelector("a")!.GetAttribute("href"));
        Assert.Empty(tab.FindAll(".ski-resort"));
    }

    [Fact]
    public async Task EachSavedResortIsACardWithItsElevationAndConditionsLinkInSavedOrder()
    {
        var inputs = new SkiInputsFake { Unit = SkiElevationUnit.Feet };
        inputs.Resorts.AddRange([
            Resort(1, "Stevens Pass", 1241, new("https://www.stevenspass.com/conditions")),
            Resort(2, "Crystal Mountain", null, null),
        ]);
        await using var context = CreateContext(inputs);

        var tab = context.Render<SkiTab>();

        Assert.Equal(["Stevens Pass", "Crystal Mountain"], tab.FindAll(".ski-resort h3").Select(heading => heading.TextContent.Trim()));
        var cards = tab.FindAll(".ski-resort");
        Assert.Equal("Elevation 4,072 ft", cards[0].QuerySelector(".ski-resort__elevation")!.TextContent.Trim());
        var link = cards[0].QuerySelector("a.ski-resort__link")!;
        Assert.Equal("https://www.stevenspass.com/conditions", link.GetAttribute("href"));
        Assert.Equal("noopener noreferrer", link.GetAttribute("rel"));
        Assert.Null(cards[1].QuerySelector(".ski-resort__facts"));
        Assert.Empty(tab.FindAll(".ski-resort__region"));
    }

    [Theory]
    [InlineData(SkiElevationUnit.Metres, "Elevation 1,241 m")]
    [InlineData(SkiElevationUnit.Feet, "Elevation 4,072 ft")]
    public async Task ElevationFollowsTheOwnersUnits(SkiElevationUnit unit, string expected)
    {
        var inputs = new SkiInputsFake { Unit = unit };
        inputs.Resorts.Add(Resort(1, "Stevens Pass", 1241, null));
        await using var context = CreateContext(inputs);

        var tab = context.Render<SkiTab>();

        Assert.Equal(expected, tab.Find(".ski-resort__elevation").TextContent.Trim());
    }

    [Fact]
    public async Task AFeatureRegionRendersOnlyOnResortsThatHaveItsFeature()
    {
        var inputs = new SkiInputsFake();
        var stevens = Resort(1, "Stevens Pass", null, null);
        stevens.Features.Set(new SnowFeature(42));
        inputs.Resorts.AddRange([stevens, Resort(2, "Crystal Mountain", null, null)]);
        await using var context = CreateContext(inputs, new SkiResortCardRegion<SnowFeature, SnowRegion>("snow"));

        var tab = context.Render<SkiTab>();

        var cards = tab.FindAll(".ski-resort");
        var region = Assert.Single(cards[0].QuerySelectorAll(".ski-resort__region"));
        Assert.Equal("snow", region.GetAttribute("data-region"));
        Assert.Equal("42 cm of new snow at Stevens Pass", region.TextContent.Trim());
        Assert.Empty(cards[1].QuerySelectorAll(".ski-resort__region"));
    }

    [Fact]
    public async Task TheCardsReloadWhenTheOwnersResortsChange()
    {
        var inputs = new SkiInputsFake();
        await using var context = CreateContext(inputs);
        var changes = context.Services.GetRequiredService<FakeOwnerChanges>();
        var tab = context.Render<SkiTab>();
        Assert.NotNull(tab.Find("[data-state=ski-empty]"));

        inputs.Resorts.Add(Resort(1, "Stevens Pass", null, null));
        await tab.InvokeAsync(() => changes.Publish(OwnerId, ISkiResorts.Resort(1)));

        tab.WaitForAssertion(() => Assert.Equal("Stevens Pass", tab.Find(".ski-resort h3").TextContent.Trim()));
    }

    private static TestResort Resort(long id, string name, double? elevation, Uri? link) =>
        new(id, name, 47, -121, elevation, link, new FeatureCollection(), NullChangeToken.Singleton);

    private static BunitContext CreateContext(SkiInputsFake inputs, params ISkiResortCardRegion[] regions)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var failures = Substitute.For<IPaneFailures>();
        var changes = new FakeOwnerChanges(OwnerId);
        context.Services.AddLogging().AddSingleton<ISkiPaneInputs>(inputs)
            .AddSingleton(failures)
            .AddSingleton(new PaneRoutes([new SettingsPaneView([new TayOs.Components.Panes.Settings.ConnectionsSection(), new SkiResortsSection()])]))
            .AddSingleton(changes)
            .AddSingleton<IOwnerChanges>(changes);
        foreach (var region in regions)
            context.Services.AddSingleton(region);
        context.AddCurrentUser(OwnerId);
        return context;
    }

    private sealed record TestResort(long Id, string Name, double Latitude, double Longitude, double? Elevation, Uri? Link,
        IFeatureCollection Features, IChangeToken ChangeToken) : ISkiResort;

    private sealed record SnowFeature(int Centimetres);

    private sealed class SnowRegion : SkiResortRegionComponent<SnowFeature>
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder) =>
            builder.AddContent(0, $"{Feature.Centimetres} cm of new snow at {Context.Resort.Name}");
    }

    private sealed class SkiInputsFake : ISkiPaneInputs
    {
        public List<ISkiResort> Resorts { get; } = [];
        public SkiElevationUnit? Unit { get; init; }

        public Task<IReadOnlyList<ISkiResort>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ISkiResort>>([.. Resorts]);
        public Task<SkiElevationUnit?> ReadUnitAsync(CancellationToken ct) => Task.FromResult(Unit);
    }
}
