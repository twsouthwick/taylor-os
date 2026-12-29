using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Settings;
using Xunit;

namespace TayOs.Panes.Tests.Settings;

[Trait("Category", "Unit")]
public sealed class SettingsTabTests
{
    private static readonly ISettingsSection[] Sections = [new SecondSection(), new FirstSection()];

    [Fact]
    public void IndexListsSectionsInRegistrationOrderWithTheirOwnIconsAndOptionalSummaries()
    {
        using var ui = CreateContext();
        var tab = Render(ui, new("settings"));
        const string Index = "nav[aria-label='Settings sections']";

        Assert.Equal("Settings", tab.Find($"{Index} h2").TextContent);
        Assert.Equal(["./settings/second", "./settings/first"],
            tab.FindAll($"{Index} ul > li > a").Select(link => link.GetAttribute("href")));
        Assert.Equal(["Second", "First"],
            tab.FindAll($"{Index} a[aria-labelledby]").Select(link => tab.Find($"#{link.GetAttribute("aria-labelledby")}").TextContent));
        Assert.Equal(["2", "1"], tab.FindAll($"{Index} a [aria-hidden=true]").Select(icon => icon.TextContent));
        var described = Assert.Single(tab.FindAll($"{Index} a[aria-describedby]"));
        Assert.Equal("./settings/second", described.GetAttribute("href"));
        Assert.Equal("Manage your sample data", tab.Find($"#{described.GetAttribute("aria-describedby")}").TextContent);
        Assert.Empty(tab.FindAll($"{Index} [aria-current], .settings-back, [aria-label='Main content']"));
    }

    [Fact]
    public void DetailRouteMarksItsSectionAndPlacesTheBackLinkBeforeTheSectionControls()
    {
        using var ui = CreateContext();
        var tab = Render(ui, new("settings", "first", ItemId: "edit"));

        var current = Assert.Single(tab.FindAll("nav[aria-label='Settings sections'] a[aria-current=page]"));
        Assert.Equal("./settings/first", current.GetAttribute("href"));
        var back = tab.Find(".settings-page > a:first-child");
        Assert.Equal("./settings", back.GetAttribute("href"));
        Assert.Equal("‹ Settings", back.TextContent.Trim());
        Assert.Equal("First", tab.Find(".settings-page h2").TextContent);
        Assert.Equal("Selected detail: edit", tab.Find("[aria-label='Main content']").TextContent);
    }

    [Fact]
    public void SectionShownInConnectionsHasNoIndexEntryOrRouteAndAnUnlistedSectionKeepsItsRoute()
    {
        ISettingsSection[] sections = [new ConnectionsFixture(), new FirstSection { Group = "places" }, new SecondSection { Unlisted = true }];
        using var ui = CreateContext(sections);
        var tab = Render(ui, new("settings"), sections);
        var routes = ui.Services.GetRequiredService<PaneRoutes>();

        Assert.Equal(["./settings/connections"],
            tab.FindAll("nav[aria-label='Settings sections'] a").Select(link => link.GetAttribute("href")));
        Assert.Null(routes.Match("settings/first"));
        Assert.Null(routes.Match("settings/first/edit"));
        Assert.Equal(new PaneDestination("settings", "second"), routes.Match("settings/second"));
    }

    [Fact]
    public void UnlistedPageGoesBackToConnectionsAndMarksItCurrent()
    {
        ISettingsSection[] sections = [new ConnectionsFixture(), new SecondSection { Unlisted = true }];
        using var ui = CreateContext(sections);
        var tab = Render(ui, new("settings", "second"), sections);

        var current = Assert.Single(tab.FindAll("nav[aria-label='Settings sections'] a[aria-current]"));
        Assert.Equal("./settings/connections", current.GetAttribute("href"));
        Assert.Equal("true", current.GetAttribute("aria-current"));
        var back = tab.Find(".settings-page > a:first-child");
        Assert.Equal("./settings/connections", back.GetAttribute("href"));
        Assert.Equal("‹ Connections", back.TextContent.Trim());
        var breadcrumb = tab.Find(".settings-page nav[aria-label='Breadcrumb']");
        Assert.Equal("Settings › Connections › Second", string.Join(" ", breadcrumb.TextContent.Split(default(char[]),
            StringSplitOptions.RemoveEmptyEntries)));
    }

    [Fact]
    public void SelectedConnectionTakesTheWholeWidthWithABreadcrumbBackToTheList()
    {
        ISettingsSection[] sections = [new ConnectionsFixture(), new SecondSection()];
        using var ui = CreateContext(sections);

        var list = Render(ui, ConnectionRoutes.List, sections);
        Assert.DoesNotContain("settings-layout--focused", list.Find(".settings-layout").ClassList);
        Assert.Empty(list.FindAll("nav[aria-label='Breadcrumb']"));

        var selected = Render(ui, ConnectionRoutes.Item("accounts", "work"), sections);
        Assert.Contains("settings-layout--focused", selected.Find(".settings-layout").ClassList);
        var breadcrumb = selected.Find(".settings-page nav[aria-label='Breadcrumb']");
        Assert.Equal("Settings › Connections", string.Join(" ", breadcrumb.TextContent.Split(default(char[]),
            StringSplitOptions.RemoveEmptyEntries)));
        Assert.Equal(["./settings", "./settings/connections"], breadcrumb.QuerySelectorAll("a").Select(link => link.GetAttribute("href")));
    }

    private static BunitContext CreateContext(ISettingsSection[]? sections = null)
    {
        var ui = new BunitContext();
        ui.Services.AddSingleton(new PaneRoutes([new SettingsPaneView(sections ?? Sections)]));
        return ui;
    }

    private static IRenderedComponent<CascadingValue<PaneNavigation>> Render(BunitContext ui, PaneDestination destination,
        ISettingsSection[]? sections = null) =>
        ui.Render<CascadingValue<PaneNavigation>>(parameters => parameters
            .Add(cascade => cascade.Value, new(destination, default))
            .AddChildContent<SettingsTab>(tab => tab
                .Add(component => component.Context, new([], null, default, default))
                .Add(component => component.Sections, sections ?? Sections)));

    private sealed class ConnectionsFixture : SettingsSectionView<FixtureTab>
    {
        public override string Id => ConnectionRoutes.SectionId;
        public override string Title => "Connections";
        public override string Icon => "C";
        public override UserFeatureRequirement ConfiguredWhen => UserFeatureRequirement.Never;
    }

    private sealed class FirstSection : SettingsSectionView<FixtureTab>
    {
        public override string Id => "first";
        public override string Title => "First";
        public override string Icon => "1";
        public string? Group { get; init; }
        public override string? ConnectionGroup => Group;
        public override IReadOnlyList<PaneDetailRoute> DetailRoutes => [PaneDetailRoute.ForSection("edit")];
        public override UserFeatureRequirement ConfiguredWhen => UserFeatureRequirement.Never;
    }

    private sealed class SecondSection : SettingsSectionView<FixtureTab>
    {
        public override string Id => "second";
        public override string Title => "Second";
        public override string Icon => "2";
        public override string Summary => "Manage your sample data";
        public bool Unlisted { get; init; }
        public override bool Listed => !Unlisted;
        public override UserFeatureRequirement ConfiguredWhen => UserFeatureRequirement.Never;
    }

    private sealed class FixtureTab : ControlPane
    {
        protected override IEnumerable<PaneControl> DescribeControls() =>
            [new PaneTextControl("detail", PaneRegion.Main, $"Selected detail: {Navigation?.Current.ItemId}")];
    }
}
