using AngleSharp.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Providers;
using TayOs.Components.Panes.Traffic;
using TayOs.Services;
using TayOs.Traffic;
using Xunit;

namespace TayOs.Panes.Tests.Providers;

[Trait("Category", "Unit")]
public sealed class ProvidersTabTests
{
    [Fact]
    public async Task SetsUpOnlyTheSelectedProviderThatRequiresSetupOnTheCascadedUser()
    {
        await using var ui = CreateUi(Environments.Production);
        var owner = Guid.NewGuid();
        var choices = Substitute.For<IUserProviders>();
        ui.Services.AddCascadingValue<ITayOsUser>(services =>
        {
            var user = new TestCurrentUser(owner, services);
            user.Features.Set(choices);
            return user;
        });
        var copilot = new IntegrationProvider("copilot", "GitHub Copilot") { Description = "Help with agent runs.", RequiresSetup = true };
        var embeddings = new IntegrationProvider("embeddings", "Embeddings") { RequiresSetup = true };
        ui.Services.AddSingleton<IProviderGroup>(new Group("AI", provider => provider == copilot, "./settings/ai"));
        var setUp = false;
        choices.ListAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            Task.FromResult<IReadOnlyList<IntegrationProviderChoice>>([new(copilot, setUp), new(embeddings, false)]));
        choices.SetEnabledAsync(copilot.Id, true, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            setUp = true;
            return Task.CompletedTask;
        });

        var tab = ui.Render<ProvidersTab>();
        Assert.Empty(tab.FindAll("[role='switch']"));
        Assert.Contains(copilot.Description, Row(tab, copilot.DisplayName).TextContent);
        Assert.Equal("./settings/ai", tab.Find("section[aria-label='AI'] > a").GetAttribute("href"));
        Button(tab, "Set up GitHub Copilot").Click();

        tab.WaitForAssertion(() =>
        {
            Assert.Contains("Set up", Row(tab, copilot.DisplayName).QuerySelector(".provider-row__status")!.TextContent);
            Assert.NotNull(Button(tab, "Remove GitHub Copilot"));
            Assert.NotNull(Button(tab, "Set up Embeddings"));
            Assert.Contains("GitHub Copilot is set up.", tab.Find("[role='status']:has(a)").TextContent);
            Assert.Equal("./settings/ai", tab.Find("[role='status'] a").GetAttribute("href"));
        });
        await choices.Received(1).SetEnabledAsync(copilot.Id, true, Arg.Any<CancellationToken>());
        await choices.DidNotReceive().SetEnabledAsync(embeddings.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProvidersSetUpByConfigurationOfferNoOnOffChoice()
    {
        await using var ui = CreateUi(Environments.Production);
        ui.Services.AddSingleton<IProviderGroup>(new Group("Feeds", provider => provider.Id == "rss", "./settings/feeds"));
        var choices = Substitute.For<IUserProviders>();
        choices.ListAsync(Arg.Any<CancellationToken>()).Returns([new(new("rss", "RSS feeds") { Description = "Follow sites." }, true)]);
        RegisterUser(ui, choices);

        var tab = ui.Render<ProvidersTab>();
        var row = Row(tab, "RSS feeds");
        Assert.Contains("Follow sites.", row.TextContent);
        Assert.Empty(row.QuerySelectorAll("button, input"));
        Assert.Equal("./settings/feeds", tab.Find("section[aria-label='Feeds'] > a").GetAttribute("href"));
        await choices.DidNotReceive().SetEnabledAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public async Task GroupsByRegistrationOrderWithSeparateFallbackAndDevelopmentGroups(string environment)
    {
        await using var ui = CreateUi(environment);
        ui.Services.AddSingleton<IProviderGroup>(new Group("First", provider => provider.Id is "first" or "sample"))
            .AddSingleton<IProviderGroup>(new Group("Second", provider => provider.Id is "second" or "first",
                "./settings/second"));
        var choices = Substitute.For<IUserProviders>();
        choices.ListAsync(Arg.Any<CancellationToken>()).Returns([
            new(new("second", "Second provider"), true),
            new(new("other", "Unclaimed provider"), true),
            new(new("first", "First provider"), false),
            new(new("sample", "Sample") { DevelopmentOnly = true }, false)
        ]);
        ui.Services.AddSingleton<IProviderGroup>(new Group("Empty", _ => false));
        RegisterUser(ui, choices);

        var tab = ui.Render<ProvidersTab>();
        string[] expected = environment == Environments.Development
            ? ["First", "Second", "Other providers", "Development samples"]
            : ["First", "Second", "Other providers"];
        Assert.Equal(expected, tab.FindAll(".provider-group h3").Select(heading => heading.TextContent));
        Assert.NotNull(Row(tab, "First provider"));
        Assert.Empty(tab.FindAll("[role='switch']"));
        Assert.Equal("./settings/second", tab.Find("section[aria-label='Second'] a").GetAttribute("href"));
        Assert.Contains("Unclaimed provider", tab.Find("section[aria-label='Other providers'] .provider-row").TextContent);
        Assert.Equal(environment == Environments.Development ? 1 : 0,
            tab.FindAll(".provider-row strong").Count(name => name.TextContent == "Sample"));
    }

    [Fact]
    public async Task ShowsContributedFeatureChoicesWithTheirProvider()
    {
        await using var ui = CreateUi(Environments.Development);
        var owner = Guid.NewGuid();
        var choices = Substitute.For<IUserProviders>();
        var settings = Substitute.For<IIntegrationProviderFeatures>();
        var provider = new IntegrationProvider("example", "Example provider") { DevelopmentOnly = true };
        ui.Services.AddCascadingValue<ITayOsUser>(services =>
        {
            var user = new TestCurrentUser(owner, services);
            user.Features.Set(choices);
            user.Features.AddKeyed(provider.Id, settings);
            return user;
        });
        var featureEnabled = false;
        choices.ListAsync(Arg.Any<CancellationToken>()).Returns([new(provider, true)]);
        settings.ListAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            Task.FromResult<IReadOnlyList<IntegrationFeatureChoice>>([new("feature", "Example feature", featureEnabled)]));
        settings.SetEnabledAsync("feature", true, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            featureEnabled = true;
            return Task.CompletedTask;
        });

        var tab = ui.Render<ProvidersTab>();
        Assert.Same(Row(tab, provider.DisplayName).ParentElement,
            Switch(tab, "Example feature").Closest(".provider-features")!.ParentElement);
        Assert.Equal("false", Switch(tab, "Example feature").GetAttribute("aria-checked"));
        Switch(tab, "Example feature").Change(true);
        tab.WaitForAssertion(() => Assert.Equal("true", Switch(tab, "Example feature").GetAttribute("aria-checked")));
        await settings.Received(1).SetEnabledAsync("feature", true, Arg.Any<CancellationToken>());
        await choices.DidNotReceive().SetEnabledAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GroupCardsLinkTheirNestedSections()
    {
        await using var ui = CreateUi(Environments.Production);
        ui.Services.AddSingleton<IProviderGroup>(new Group("Places", provider => provider.Id == "search"))
            .AddSingleton<IProviderGroup>(new Group("Feeds", _ => false))
            .AddSingleton<ISettingsSection>(new Section("places", "Saved places", "Places"))
            .AddSingleton<ISettingsSection>(new Section("feeds", "Followed feeds", "Feeds"))
            .AddSingleton<ISettingsSection>(new Section("top", "Top level", null));
        var choices = Substitute.For<IUserProviders>();
        choices.ListAsync(Arg.Any<CancellationToken>()).Returns([new(new("search", "Place search"), false)]);
        RegisterUser(ui, choices);

        var tab = ui.Render<ProvidersTab>();
        var places = tab.Find("section#provider-goal-Places[aria-label='Places']");
        Assert.NotNull(Row(tab, "Place search"));
        var link = Assert.Single(places.QuerySelectorAll(".provider-group__sections a"));
        Assert.Equal("./settings/places", link.GetAttribute("href"));
        Assert.Equal("Saved places", tab.Find($"#{link.GetAttribute("aria-labelledby")}").TextContent);
        Assert.Equal("Saved places summary", tab.Find($"#{link.GetAttribute("aria-describedby")}").TextContent);
        var feeds = tab.Find("section#provider-goal-Feeds");
        Assert.Empty(feeds.QuerySelectorAll(".provider-row"));
        Assert.Equal("./settings/feeds", Assert.Single(feeds.QuerySelectorAll("a")).GetAttribute("href"));
        Assert.Empty(tab.FindAll("a[href='./settings/top']"));
    }

    [Fact]
    public async Task TrafficGroupsCameraProvidersAndLinksToSavedCameras()
    {
        await using var ui = CreateUi(Environments.Production);
        ui.Services.AddSingleton<IProviderGroup, TrafficCamerasSection.Group>()
            .AddSettingsSection<TrafficCamerasSection>();
        var snapshots = new IntegrationProvider("snapshots", "Snapshot service")
        {
            Capabilities = [typeof(ITrafficCameraCatalog)],
        };
        var setup = new IntegrationProvider("setup", "Camera search")
        {
            SetupCapabilities = [typeof(ITrafficCameraCatalog)],
        };
        var keyed = new IntegrationProvider("keyed", "Keyed cameras")
        {
            Capabilities = [typeof(ITrafficCameraCatalog)],
            RequiresSetup = true,
        };
        var choices = Substitute.For<IUserProviders>();
        choices.ListAsync(Arg.Any<CancellationToken>()).Returns([
            new(snapshots, true), new(setup, true), new(keyed, false) { Configured = false }, new(new("other", "Other service"), true),
        ]);
        RegisterUser(ui, choices);

        var tab = ui.Render<ProvidersTab>();
        const string region = "section#provider-goal-traffic[aria-label='Traffic']";
        var traffic = tab.Find(region);
        Assert.Equal(["Snapshot service", "Camera search", "Keyed cameras"],
            traffic.QuerySelectorAll(".provider-row strong").Select(name => name.TextContent));
        var unconfigured = Row(tab, "Keyed cameras");
        Assert.Contains("Not configured on this server.", unconfigured.TextContent);
        Assert.Empty(unconfigured.QuerySelectorAll("button, a"));
        Assert.Equal("Other service", tab.Find("section[aria-label='Other providers'] .provider-row strong").TextContent);
        var nested = Assert.Single(traffic.QuerySelectorAll(".provider-group__sections a"));
        Assert.Contains("Traffic cameras", nested.TextContent);
        Assert.Equal("./settings/traffic-cameras", nested.GetAttribute("href"));

        var next = tab.Find($"{region} > a");
        Assert.Equal("Choose cameras", next.TextContent.Trim());
        Assert.Equal("./settings/traffic-cameras", next.GetAttribute("href"));
    }

    private static IElement Row(IRenderedComponent<ProvidersTab> tab, string name) =>
        tab.FindAll(".provider-row").Single(row => row.QuerySelector("strong")!.TextContent == name);

    private static IElement Button(IRenderedComponent<ProvidersTab> tab, string text) =>
        tab.FindAll("button").Single(button => button.TextContent.Trim() == text);

    private static IElement Switch(IRenderedComponent<ProvidersTab> tab, string name) =>
        tab.Find($"input[type='checkbox'][role='switch'][aria-label='{name}']");

    private static BunitContext CreateUi(string environment)
    {
        var ui = new BunitContext();
        var host = Substitute.For<IHostEnvironment>();
        host.EnvironmentName.Returns(environment);
        ui.Services.AddLogging().AddSingleton(Substitute.For<IPaneFailures>()).AddSingleton(host);
        return ui;
    }

    private static void RegisterUser(BunitContext ui, IUserProviders choices) =>
        ui.Services.AddCascadingValue<ITayOsUser>(services =>
        {
            var user = new TestCurrentUser(Guid.NewGuid(), services);
            user.Features.Set(choices);
            return user;
        });

    private sealed class Section(string id, string title, string? group) : ISettingsSection
    {
        public string Id => id;
        public string Title => title;
        public string Icon => "•";
        public string Summary => $"{title} summary";
        public string? ProviderGroup => group;
        public Microsoft.AspNetCore.Components.RenderFragment<PaneViewContext> Content => _ => _ => { };
        public UserFeatureRequirement ConfiguredWhen => UserFeatureRequirement.Never;
    }

    private sealed record Group(string Title, Func<IntegrationProvider, bool> Predicate, string? Link = null) : IProviderGroup
    {
        public string Id => Title;
        public string Description => $"{Title} description";
        public bool Claims(IntegrationProvider provider) => Predicate(provider);
        public PaneButton? NextStep => Link is null ? null : new($"Set up {Title}", default) { Href = Link, SameTab = true };
    }
}
