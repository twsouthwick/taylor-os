using Bunit;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Settings;
using TayOs.Components.Panes.Ski;
using TayOs.Mountains;
using Xunit;

namespace TayOs.Panes.Tests.Ski;

[Trait("Category", "Unit")]
public sealed class PassConditionsRegionTests
{
    [Fact]
    public async Task ShowsTheSourceTimestampAndPlainTextWithDirectionSpecificWarnings()
    {
        // Arrange
        await using var ui = CreateContext();
        var report = new PassConditionsReport([
            new("Fixture Pass", 5, 1000, "Snow <strong>and ice</strong>.", [
                new("Eastbound", "Chains required", PassRestrictionKind.Restricted),
                new("Westbound", "Closed", PassRestrictionKind.Closed),
            ], -5, new(2026, 12, 29, 1, 0, 0, TimeSpan.FromHours(-8)),
                new("https://roads.example.test/pass"), new("Fixture DOT"), IsStale: true),
        ]);
        var feature = Feature(report);

        // Act
        var card = Render(ui, feature);

        // Assert
        Assert.Equal("Fixture Pass", card.Find("h5 a").TextContent);
        Assert.Equal("https://roads.example.test/pass", card.Find("h5 a").GetAttribute("href"));
        Assert.Equal("2026-12-29T01:00:00.0000000-08:00", card.Find("time").GetAttribute("datetime"));
        Assert.Contains("Fixture DOT", card.Markup);
        Assert.Contains("Snow &lt;strong&gt;and ice&lt;/strong&gt;.", card.Markup);
        Assert.Equal("Chains required", card.Find(".pass-restricted dd").TextContent);
        Assert.Equal("Closed", card.Find(".pass-closed dd").TextContent);
        Assert.Contains("last available report", card.Find(".pass-stale").TextContent);
    }

    [Fact]
    public async Task ShowsAServiceDetailLinkInsteadOfAnEmptyReportWhenSetupIsRequired()
    {
        // Arrange
        await using var ui = CreateContext();
        var feature = Feature(new([]) { SetupServiceIds = ["fixture-pass-conditions"] });

        // Act
        var card = Render(ui, feature);

        // Assert
        Assert.Equal("./connections/ski-resorts/~s~fixture-pass-conditions", card.Find("a").GetAttribute("href"));
        Assert.Empty(card.FindAll(".pass-list"));
    }

    private static BunitContext CreateContext()
    {
        var ui = new BunitContext();
        ui.Services.AddLogging().AddSingleton(TimeProvider.System).AddSingleton(Substitute.For<IPaneFailures>())
            .AddSingleton(new PaneRoutes([new TayOs.Components.Panes.Settings.ConnectionsPaneView()]));
        return ui;
    }

    private static IPassConditionsFeature Feature(PassConditionsReport report)
    {
        var feature = Substitute.For<IPassConditionsFeature>();
        feature.ReadAsync(Arg.Any<CancellationToken>()).Returns(report);
        return feature;
    }

    private static IRenderedComponent<PassConditionsRegion> Render(BunitContext ui, IPassConditionsFeature feature) =>
        ui.Render<PassConditionsRegion>(p => p.Add(x => x.Feature, feature)
            .Add(x => x.Context, new SkiResortRegionContext(Substitute.For<ISkiResort>(), SkiElevationUnit.Feet)));
}
