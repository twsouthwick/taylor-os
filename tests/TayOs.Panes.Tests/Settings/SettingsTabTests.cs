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
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    private static readonly ISettingsSection[] Sections = [new SecondSection(), new FirstSection()];

    [Fact]
    public void ShowsTheSignedInAccountThenEachPreferenceSectionThenTheRevision()
    {
        using var ui = CreateContext(Commit);
        ui.AddAuthorization().SetAuthorized("alice@example.com");

        var tab = Render(ui, new("settings"));

        Assert.Equal(["Account", "Second", "First", "About"],
            tab.FindAll(".settings-group").Select(group => group.QuerySelector("h2")?.TextContent));
        Assert.Equal("alice@example.com", tab.Find("[data-state=settings-account-name]").TextContent);
        Assert.Equal("auth/sign-out", tab.Find(".settings-group form").GetAttribute("action"));
        Assert.Equal(Commit, tab.Find(".settings-group code").TextContent);
        Assert.Empty(tab.FindAll("nav, a[href*='connections'], a[href*='pages']"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0123456")]
    [InlineData("0123456789abcdef0123456789abcdef0123456z")]
    public void OmitsTheRevisionWithoutAFullCommitSha(string? revision)
    {
        using var ui = CreateContext(revision);
        ui.AddAuthorization().SetAuthorized("alice@example.com");

        var tab = Render(ui, new("settings"));

        Assert.Empty(tab.FindAll("code"));
        Assert.DoesNotContain("Git revision", tab.Markup);
    }

    [Fact]
    public void SectionShownInConnectionsIsLeftOutAndEachPreferenceKeepsItsRoute()
    {
        ISettingsSection[] sections = [new FirstSection { Group = "places" }, new SecondSection()];
        using var ui = CreateContext(null, sections);
        ui.AddAuthorization();
        var tab = Render(ui, new("settings", "second"), sections);
        var routes = ui.Services.GetRequiredService<PaneRoutes>();

        Assert.Equal(["Account", "Second"],
            tab.FindAll(".settings-group").Select(group => group.QuerySelector("h2")?.TextContent));
        Assert.NotNull(tab.Find("[data-state=settings-account-unavailable]"));
        Assert.Null(routes.Match("settings/first"));
        Assert.Equal(new PaneDestination("settings", "second"), routes.Match("settings/second"));
        Assert.Equal("./settings/second", routes.Href(new PaneDestination("settings", "second")));
    }

    private static BunitContext CreateContext(string? revision, ISettingsSection[]? sections = null)
    {
        var ui = new BunitContext();
        ui.Services.AddSingleton(new PaneRoutes([new SettingsPaneView(sections ?? Sections)]))
            .AddSingleton(new DeploymentRevision(revision));
        return ui;
    }

    private static IRenderedComponent<CascadingValue<PaneNavigation>> Render(BunitContext ui, PaneDestination destination,
        ISettingsSection[]? sections = null) =>
        ui.Render<CascadingValue<PaneNavigation>>(parameters => parameters
            .Add(cascade => cascade.Value, new(destination, default))
            .AddChildContent<SettingsTab>(tab => tab
                .Add(component => component.Context, new([], null, default, default))
                .Add(component => component.Sections, sections ?? Sections)));

    private sealed class FirstSection : SettingsSectionView<FixtureTab>
    {
        public override string Id => "first";
        public override string Title => "First";
        public override string Icon => "1";
        public string? Group { get; init; }
        public override string? ConnectionGroup => Group;
        public override UserFeatureRequirement ConfiguredWhen => UserFeatureRequirement.Never;
    }

    private sealed class SecondSection : SettingsSectionView<FixtureTab>
    {
        public override string Id => "second";
        public override string Title => "Second";
        public override string Icon => "2";
        public override UserFeatureRequirement ConfiguredWhen => UserFeatureRequirement.Never;
    }

    private sealed class FixtureTab : ControlPane
    {
        protected override IEnumerable<PaneControl> DescribeControls() => [];
    }
}
