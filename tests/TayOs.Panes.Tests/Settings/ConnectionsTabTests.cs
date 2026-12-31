using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Settings;
using TayOs.Components.Panes.Ski;
using TayOs.Components.Panes.Traffic;
using TayOs.Components.Panes.Weather;
using TayOs.Models;
using TayOs.Mountains;
using TayOs.Services;
using TayOs.Traffic;
using TayOs.Weather;
using Xunit;

namespace TayOs.Panes.Tests.Settings;

[Trait("Category", "Unit")]
public sealed class ConnectionsTabTests
{
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly ConnectionAttention Expired = new("Reconnect needed", "Sign in again to restore access.");
    private static readonly ConnectionAttention Unavailable = new("Source unavailable", "Manage the source to restore access.");

    [Fact]
    public async Task ListsNeedsAttentionFirstThenEachGroupInRegistrationOrder()
    {
        // Arrange
        var accounts = new FakeGroup("accounts", "Accounts", "Connect an account",
            [new("work", "Work mail", "Outlook"), new("home", "Home", "Gmail", Expired)]) { HasSettings = true };
        var places = new FakeGroup("places", "Places", "Save a place", [new("7", "Cabin", "Leavenworth", Unavailable)]);
        await using var ui = CreateContext(accounts, places);

        // Act
        var tab = Render(ui, ConnectionRoutes.List);

        // Assert
        Assert.Equal(["Home", "Cabin"], tab.FindAll(".connections-attention li .connection-row__title").Select(title => title.TextContent));
        Assert.Equal(["./connections/accounts/home", "./connections/places/7"],
            tab.FindAll(".connections-attention a").Select(link => link.GetAttribute("href")));
        Assert.Contains("Sign in again to restore access.", tab.Find(".connections-attention").TextContent);
        Assert.Equal(["accounts", "places"], tab.FindAll(".connections-group").Select(group => group.GetAttribute("data-group")));
        Assert.Equal(["2 saved", "1 saved"], tab.FindAll(".connections-group__count").Select(count => count.TextContent));
        Assert.Equal(["Work mail", "Home"],
            tab.FindAll("[data-group=accounts] .connections-group__rows .connection-row__title").Select(title => title.TextContent));
        Assert.Equal(["./connections/accounts/add", "./connections/places/add"],
            tab.FindAll(".connections-group__add").Select(link => link.GetAttribute("href")));
        Assert.Equal("./connections/accounts", tab.Find("[data-group=accounts] h3 a").GetAttribute("href"));
        Assert.Empty(tab.FindAll("[data-group=places] h3 a"));
        Assert.Empty(tab.FindAll("[aria-current], .connection-detail-head"));
    }

    [Fact]
    public async Task HidesNeedsAttentionWhenNothingNeedsIt()
    {
        // Arrange
        await using var ui = CreateContext(new FakeGroup("accounts", "Accounts", "Connect an account", [new("work", "Work", "Outlook")]));

        // Act
        var tab = Render(ui, ConnectionRoutes.List);

        // Assert
        Assert.Empty(tab.FindAll(".connections-attention"));
        Assert.Single(tab.FindAll(".connections-group__rows li"));
    }

    [Fact]
    public async Task TheListOffersAddConnectionWithoutAddLinksForGroupsThatCannotAdd()
    {
        // Arrange
        await using var ui = CreateChooserContext();

        // Act
        var list = Render(ui, ConnectionRoutes.List);

        // Assert
        Assert.Contains("Add connection", list.Find("a[href='./connections/add']").TextContent);
        Assert.Empty(list.FindAll("a[href='./connections/services/add']"));
    }

    [Fact]
    public async Task AddConnectionOffersOwnerChoicesInRegistrationOrder()
    {
        // Arrange
        await using var ui = CreateChooserContext();
        var routes = ui.Services.GetRequiredService<PaneRoutes>();
        var start = Render(ui, ConnectionRoutes.List).Find("a[href='./connections/add']");

        // Act
        var tab = Render(ui, routes.Match(start.GetAttribute("href")![2..])!);

        // Assert
        var chooser = tab.Find("[aria-labelledby=connection-chooser-title]");
        Assert.Equal(["Connect an account", "Save a place"], chooser.QuerySelectorAll("strong").Select(node => node.TextContent));
        Assert.Equal(["Bring in mail.", "See local forecasts."], chooser.QuerySelectorAll("small").Select(node => node.TextContent));
        Assert.Equal(ConnectionRoutes.Add("places"), routes.Match(chooser.QuerySelectorAll("a")[1].GetAttribute("href")![2..]));
        Assert.Contains("fromChooser=true", chooser.QuerySelectorAll("a")[1].GetAttribute("href"));
    }

    private static BunitContext CreateChooserContext()
    {
        var accounts = new FakeGroup("accounts", "Accounts", "Connect an account", []) { AddDescription = "Bring in mail." };
        var places = new FakeGroup("places", "Places", "Save a place", []) { AddDescription = "See local forecasts." };
        var services = new FakeGroup("services", "Services", null, []) { HasSettings = true };
        return CreateContext(accounts, services, places);
    }

    [Fact]
    public async Task CompletionShowsConfirmationWithTheSelectedItem()
    {
        // Arrange
        await using var ui = CreateContext(new FakeGroup("places", "Places", "Save a place", [new("7", "Cabin", "Leavenworth")]));

        // Act
        var tab = Render(ui, ConnectionRoutes.Item("places", "7"), confirmation: "Saved Cabin.");

        // Assert
        Assert.Equal(PaneRegion.Detail, tab.RegionOf("connection-added"));
        Assert.Equal(PaneRegion.Detail, tab.RegionOf("row-7"));
        Assert.Contains("Saved Cabin.", tab.Find("[data-state=connection-added][role=status]").TextContent);
        Assert.Equal("Row 7", tab.Find("[data-owner]").TextContent);
        Assert.Equal("./connections/places/7", tab.Find("a[aria-current=true]").GetAttribute("href"));
    }

    [Fact]
    public async Task WithNothingConnectedExplainsEachKindIsOptionalAndOffersEveryAddAction()
    {
        // Arrange
        await using var ui = CreateContext(new FakeGroup("accounts", "Accounts", "Connect an account", []) { HasSettings = true },
            new FakeGroup("places", "Places", "Save a place", []));

        // Act
        var tab = Render(ui, ConnectionRoutes.List);

        // Assert
        var empty = tab.Find(".connections-empty");
        Assert.Equal("Nothing connected yet", empty.QuerySelector("h3")!.TextContent);
        Assert.Contains("Each kind of connection is optional.", empty.TextContent);
        Assert.Equal(["./connections/accounts", "./connections/accounts/add", "./connections/places/add"],
            empty.QuerySelectorAll("a").Select(link => link.GetAttribute("href")));
        Assert.Equal("Account settings", tab.Find(".connections-empty__settings").TextContent);
        Assert.Empty(tab.FindAll(".connections-group"));
    }

    [Fact]
    public async Task AFailedReloadOfAnEmptyGroupStillOffersRetry()
    {
        // Arrange
        var accounts = new FakeGroup("accounts", "Accounts", "Connect an account", []);
        await using var ui = CreateContext(accounts, new FakeGroup("places", "Places", "Save a place", []));
        var tab = Render(ui, ConnectionRoutes.List);
        tab.WaitForElement(".connections-empty");
        accounts.Fail = true;

        // Act
        await tab.InvokeAsync(() => Changes(ui).Publish(OwnerId, FakeGroup.Topic));

        // Assert
        tab.WaitForAssertion(() => Assert.Contains("Accounts are temporarily unavailable.", tab.Find("[data-group=accounts]").TextContent));
        Assert.Empty(tab.FindAll(".connections-empty"));
        Assert.Single(tab.FindAll("[data-group=accounts] button"));
    }

    [Fact]
    public async Task ARefreshThatKeepsTheSelectedRowStaysOnIt()
    {
        // Arrange
        PaneDestination? navigated = null;
        var places = new FakeGroup("places", "Places", "Save a place", [new("7", "Cabin", "Leavenworth"), new("8", "Home", "Seattle")]);
        await using var ui = CreateContext(places);
        var tab = Render(ui, ConnectionRoutes.Item("places", "7"), destination => navigated = destination);
        places.Rows = [new("7", "Cabin", "Leavenworth")];

        // Act
        await tab.InvokeAsync(() => Changes(ui).Publish(OwnerId, FakeGroup.Topic));

        // Assert
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll(".connections-group__rows li")));
        Assert.Null(navigated);
    }

    [Fact]
    public async Task ARefreshThatRemovesTheSelectedRowReturnsToTheList()
    {
        // Arrange
        PaneDestination? navigated = null;
        var places = new FakeGroup("places", "Places", "Save a place", [new("7", "Cabin", "Leavenworth"), new("8", "Home", "Seattle")]);
        await using var ui = CreateContext(places);
        var tab = Render(ui, ConnectionRoutes.Item("places", "7"), destination => navigated = destination);
        places.Rows = [new("8", "Home", "Seattle")];

        // Act
        await tab.InvokeAsync(() => Changes(ui).Publish(OwnerId, FakeGroup.Topic));

        // Assert
        tab.WaitForAssertion(() => Assert.Equal(ConnectionRoutes.List, navigated));
    }

    private static FakeOwnerChanges Changes(BunitContext ui) => (FakeOwnerChanges)ui.Services.GetRequiredService<IOwnerChanges>();

    [Fact]
    public async Task SelectedRowShowsItsOwnerDetailWithAHeaderAndTheOwnersPresentation()
    {
        // Arrange
        var accounts = new FakeGroup("accounts", "Accounts", "Connect an account", [new("home", "Home", "Gmail", Expired)]);
        await using var ui = CreateContext(accounts);

        // Act
        var tab = Render(ui, ConnectionRoutes.Item("accounts", "home"));

        // Assert
        Assert.Equal("Home", tab.Shell().DetailLabel);
        Assert.Equal(PaneDetailPresentation.TallSheet, tab.Shell().DetailPresentation);
        Assert.Equal(["connection-detail-header", "row-home"], tab.RegionControlIds(PaneRegion.Detail));
        Assert.Equal("Accounts", tab.Find(".connection-detail-head__group").TextContent);
        Assert.Contains("Sign in again to restore access.", tab.Find(".connection-detail-head").TextContent);
        Assert.Equal("Row home", tab.Find("[data-owner]").TextContent);
        Assert.All(tab.FindAll("a[aria-current=true]"), link => Assert.Equal("./connections/accounts/home", link.GetAttribute("href")));
        Assert.Equal(2, tab.FindAll("a[aria-current=true]").Count);
    }

    [Theory]
    [InlineData(ConnectionDetailKind.Add, "Connect an account", "add", "Adding")]
    [InlineData(ConnectionDetailKind.Group, "Account settings", "settings", "Settings")]
    public async Task GroupSettingsAndAddFlowOpenInTheSameDetail(ConnectionDetailKind kind, string label, string control, string content)
    {
        // Arrange
        var accounts = new FakeGroup("accounts", "Accounts", "Connect an account", [new("work", "Work", "Outlook")]) { HasSettings = true };
        await using var ui = CreateContext(accounts);

        // Act
        var tab = Render(ui, kind == ConnectionDetailKind.Add ? ConnectionRoutes.Add("accounts") : ConnectionRoutes.Group("accounts"));

        // Assert
        Assert.Equal(label, tab.Shell().DetailLabel);
        Assert.Equal(PaneRegion.Detail, tab.RegionOf(control));
        Assert.Equal(content, tab.Find("[data-owner]").TextContent);
        Assert.Equal(kind == ConnectionDetailKind.Add ? "./connections/accounts/add" : "./connections/accounts",
            tab.Find("a[aria-current=true]").GetAttribute("href"));
    }

    [Fact]
    public async Task AnUnknownGroupExplainsItIsNotAvailable()
    {
        // Arrange
        await using var ui = CreateContext(new FakeGroup("accounts", "Accounts", "Connect an account", []));

        // Act
        var tab = Render(ui, ConnectionRoutes.Group("retired"));

        // Assert
        Assert.Equal(PaneRegion.Detail, tab.RegionOf("connection-missing"));
        Assert.Contains("This kind of connection isn't available.", tab.Find("[data-state=connection-missing]").TextContent);
    }

    [Fact]
    public async Task AnUnknownGroupLeadsBackToTheList()
    {
        // Arrange
        PaneDestination? navigated = null;
        await using var ui = CreateContext(new FakeGroup("accounts", "Accounts", "Connect an account", []));
        var tab = Render(ui, ConnectionRoutes.Group("retired"), destination => navigated = destination);

        // Act
        await tab.Find("[data-state=connection-missing] button.pane-action").ClickAsync(new());

        // Assert
        Assert.Equal(ConnectionRoutes.List, navigated);
    }

    [Fact]
    public async Task ServiceDetailDescribesOnlyItsOwnProvider()
    {
        // Arrange
        var service = new AssistanceServices();
        await using var ui = service.CreateContext();

        // Act
        var tab = Render(ui, ConnectionRoutes.Service("assistance", service.Copilot.Id));

        // Assert
        Assert.Equal(["GitHub Copilot", "Embeddings"], tab.FindAll("[data-group=assistance] .connection-row__title").Select(row => row.TextContent));
        Assert.Equal(PaneRegion.Detail, tab.RegionOf("service-assistance-copilot"));
        Assert.Equal(service.Copilot.Description, tab.Find(".control-text").TextContent);
        Assert.Single(tab.FindAll("[role=switch]"));
    }

    [Fact]
    public async Task SwitchingOnAServiceConfirmsItIsSetUp()
    {
        // Arrange
        var service = new AssistanceServices();
        await using var ui = service.CreateContext();
        var tab = Render(ui, ConnectionRoutes.Service("assistance", service.Copilot.Id));

        // Act
        await tab.Find("[role=switch][aria-label='GitHub Copilot']").ChangeAsync(true);

        // Assert
        tab.WaitForAssertion(() => Assert.Contains("GitHub Copilot is set up.", tab.Find("[data-state=service-confirmation]").TextContent));
        await service.Choices.DidNotReceive().SetEnabledAsync(service.Embeddings.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SwitchingOnAServiceFeatureSavesThatFeature()
    {
        // Arrange
        var service = new AssistanceServices();
        await using var ui = service.CreateContext();
        var tab = await service.RenderEnabledAsync(ui);

        // Act
        await tab.Find("[role=switch][aria-label=Summaries]").ChangeAsync(true);

        // Assert
        Assert.Equal("true", tab.Find("[role=switch][aria-label=Summaries]").GetAttribute("aria-checked"));
        await service.Settings.Received(1).SetEnabledAsync("summaries", true, Arg.Any<CancellationToken>());
        await service.Settings.DidNotReceive().SetEnabledAsync("triage", Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EachServiceFeatureSwitchSavesOnlyItsOwnFeature()
    {
        // Arrange
        var service = new AssistanceServices();
        await using var ui = service.CreateContext();
        var tab = await service.RenderEnabledAsync(ui);
        await tab.Find("[role=switch][aria-label=Summaries]").ChangeAsync(true);

        // Act
        await tab.Find("[role=switch][aria-label=Triage]").ChangeAsync(true);

        // Assert
        await service.Settings.Received(1).SetEnabledAsync("summaries", true, Arg.Any<CancellationToken>());
        await service.Settings.Received(1).SetEnabledAsync("triage", true, Arg.Any<CancellationToken>());
        await service.Choices.DidNotReceive().SetEnabledAsync(service.Embeddings.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("Production", false)]
    [InlineData("Development", true)]
    public async Task ShowsUnclaimedServicesAndOnlyShowsSamplesInDevelopment(string environment, bool development)
    {
        // Arrange
        var choices = Substitute.For<IUserProviders>();
        var configured = new IntegrationProvider("fixture", "A keyed service") { RequiresSetup = true };
        choices.ListAsync(Arg.Any<CancellationToken>()).Returns([
            new(configured, false) { Configured = false },
            new(new("sample", "Sample provider") { DevelopmentOnly = true }, true)]);
        await using var ui = CreateContext([new Assistance()], user => user.Features.Set(choices), environment);

        // Act
        var tab = Render(ui, ConnectionRoutes.Service("other-services", configured.Id));

        // Assert
        Assert.Contains("Not configured on this server", tab.Find("[data-group=other-services]").TextContent);
        Assert.Equal(PaneRegion.Detail, tab.RegionOf("service-other-services-fixture"));
        Assert.Contains("An administrator needs to add its key.", tab.Find("[data-state=service-unconfigured]").TextContent);
        Assert.Empty(tab.FindAll("[role=switch]"));
        Assert.Equal(development, tab.FindAll("[data-group=development-samples]").Count > 0);
    }

    [Fact]
    public async Task AnOptInTrafficServiceCanBeSwitchedOn()
    {
        // Arrange
        var choices = TrafficChoices(out var drive, out _);
        await using var ui = CreateTrafficContext(choices);
        var tab = Render(ui, ConnectionRoutes.Service("traffic-cameras", drive.Id));

        // Act
        await tab.Find("[role=switch][aria-label='Optional cameras']").ChangeAsync(true);

        // Assert
        await choices.Received(1).SetEnabledAsync(drive.Id, true, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ATrafficServiceMissingItsServerKeyCannotBeSwitchedOn()
    {
        // Arrange
        var choices = TrafficChoices(out _, out var keyed);
        await using var ui = CreateTrafficContext(choices);

        // Act
        var tab = Render(ui, ConnectionRoutes.Service("traffic-cameras", keyed.Id));

        // Assert
        Assert.Contains("Not configured on this server", tab.Find("[data-group=traffic-cameras]").TextContent);
        Assert.Contains("Not configured on this server", tab.Find("[data-state=service-unconfigured]").TextContent);
        Assert.Empty(tab.FindAll("[role=switch]"));
    }

    private static IUserProviders TrafficChoices(out IntegrationProvider drive, out IntegrationProvider keyed)
    {
        var choices = Substitute.For<IUserProviders>();
        drive = new IntegrationProvider("drive", "Optional cameras")
        {
            Capabilities = [typeof(ITrafficCameraCatalog)], RequiresSetup = true
        };
        keyed = drive with { Id = "keyed", DisplayName = "Keyed cameras" };
        choices.ListAsync(Arg.Any<CancellationToken>()).Returns([new(drive, false), new(keyed, false) { Configured = false }]);
        return choices;
    }

    private static BunitContext CreateTrafficContext(IUserProviders choices)
    {
        var catalog = Substitute.For<ITrafficSettingsInputs>();
        catalog.ReadAsync(Arg.Any<CancellationToken>()).Returns(new TrafficSettingsData([], []));
        return CreateContext([new TrafficConnections()], user =>
        {
            user.Features.Set(choices);
            user.Features.Set(catalog);
        });
    }

    private sealed class AssistanceServices
    {
        private bool _enabled;
        private bool _summaries;

        public AssistanceServices()
        {
            Choices.ListAsync(Arg.Any<CancellationToken>()).Returns(_ =>
                Task.FromResult<IReadOnlyList<IntegrationProviderChoice>>([new(Copilot, _enabled), new(Embeddings, false)]));
            Choices.SetEnabledAsync(Copilot.Id, true, Arg.Any<CancellationToken>()).Returns(_ =>
            {
                _enabled = true;
                return Task.CompletedTask;
            });
            Settings.ListAsync(Arg.Any<CancellationToken>()).Returns(_ =>
                Task.FromResult<IReadOnlyList<IntegrationFeatureChoice>>([
                    new("summaries", "Summaries", _summaries), new("triage", "Triage", false)]));
            Settings.SetEnabledAsync("summaries", true, Arg.Any<CancellationToken>()).Returns(_ =>
            {
                _summaries = true;
                return Task.CompletedTask;
            });
        }

        public IntegrationProvider Copilot { get; } = new("copilot", "GitHub Copilot") { Description = "Help with agent runs.", RequiresSetup = true };
        public IntegrationProvider Embeddings { get; } = new("embeddings", "Embeddings") { RequiresSetup = true };
        public IUserProviders Choices { get; } = Substitute.For<IUserProviders>();
        public IIntegrationProviderFeatures Settings { get; } = Substitute.For<IIntegrationProviderFeatures>();

        public BunitContext CreateContext() => ConnectionsTabTests.CreateContext([new Assistance()], user =>
        {
            user.Features.Set(Choices);
            user.Features.AddKeyed(Copilot.Id, Settings);
        });

        public async Task<IRenderedComponent<CascadingValue<PaneNavigation>>> RenderEnabledAsync(BunitContext ui)
        {
            var tab = Render(ui, ConnectionRoutes.Service("assistance", Copilot.Id));
            await tab.Find("[role=switch][aria-label='GitHub Copilot']").ChangeAsync(true);
            tab.WaitForAssertion(() => Assert.NotEmpty(tab.FindAll("[role=switch][aria-label=Summaries]")));
            return tab;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADisabledRadarServiceNeedsAttentionOnlyWhenACoveredPlaceIsSaved(bool covered)
    {
        // Arrange
        var choices = Substitute.For<IUserProviders>();
        choices.ListAsync(Arg.Any<CancellationToken>()).Returns([
            new(new("radar", "Fixture radar") { RequiresSetup = true, Capabilities = [typeof(IRadarFeature)] }, false)]);
        var place = Substitute.For<IWeatherPlace>();
        place.Id.Returns(1);
        place.Name.Returns("Cabin");
        place.Features.Returns(new FeatureCollection());
        if (covered)
            place.Features.Set(Substitute.For<IRadarFeature>());
        var places = Substitute.For<IUserWeatherPlaces>();
        places.ListAsync(Arg.Any<CancellationToken>()).Returns([place]);
        var saved = Substitute.For<IWeatherPlaces>();
        saved.ListAsync(Arg.Any<CancellationToken>()).Returns([]);
        await using var ui = CreateContext([new WeatherConnections()], user =>
        {
            user.Features.Set(choices);
            user.Features.Set(places);
            user.Features.Set(saved);
            user.Features.AddKeyed("1", place);
        });

        // Act
        var tab = Render(ui, ConnectionRoutes.List);

        // Assert
        Assert.Contains("Fixture radar", tab.Find("[data-group=weather]").TextContent);
        if (covered)
        {
            var item = tab.Find(".connections-attention a");
            Assert.Contains("Radar is unavailable for saved weather places.", item.TextContent);
            Assert.Equal("./connections/weather/~s~radar", item.GetAttribute("href"));
        }
        else
            Assert.Empty(tab.FindAll(".connections-attention"));
    }

    [Theory]
    [InlineData(typeof(ISnowDepthFeature))]
    [InlineData(typeof(IPassConditionsFeature))]
    public async Task SkiServicesOpenInTheirOwnGroup(Type capability)
    {
        // Arrange
        var service = new IntegrationProvider("fixture-ski-service", "Fixture ski service")
        {
            Capabilities = [capability], RequiresSetup = true
        };
        var choices = Substitute.For<IUserProviders>();
        choices.ListAsync(Arg.Any<CancellationToken>()).Returns([new(service, false)]);
        var ski = Substitute.For<ISkiSettingsInputs>();
        ski.ListAsync(Arg.Any<CancellationToken>()).Returns([]);
        await using var ui = CreateContext([new SkiConnections()], user =>
        {
            user.Features.Set(choices);
            user.Features.Set(ski);
        });

        // Act
        var tab = Render(ui, ConnectionRoutes.Service("ski-resorts", service.Id));

        // Assert
        Assert.Equal("Ski resorts", tab.Find(".connection-detail-head__group").TextContent);
        Assert.Equal("Fixture ski service", tab.Shell().DetailLabel);
        Assert.Equal(PaneRegion.Detail, tab.RegionOf("service-ski-resorts-fixture-ski-service"));
        Assert.Single(tab.FindAll("[role=switch]"));
    }

    [Theory]
    [InlineData(false, true, "2 saved")]
    [InlineData(true, false, "1 saved")]
    public async Task WeatherRowsRefreshWhenSampleWeatherIsEnabledOrItsProviderIsDisabled(bool shownBefore, bool featuresChanged,
        string count)
    {
        // Arrange
        var cabin = Substitute.For<IWeatherPlace>();
        cabin.Id.Returns(1);
        cabin.Name.Returns("Cabin");
        var sample = Substitute.For<IWeatherPlace>();
        sample.Name.Returns("Sample Weather Place");
        var places = Substitute.For<IUserWeatherPlaces>();
        var showSample = shownBefore;
        places.ListAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            Task.FromResult<IReadOnlyList<IWeatherPlace>>(showSample ? [cabin, sample] : [cabin]));
        var saved = Substitute.For<IWeatherPlaces>();
        saved.ListAsync(Arg.Any<CancellationToken>()).Returns([]);
        await using var ui = CreateContext([new WeatherConnections()], user =>
        {
            user.Features.Set(places);
            user.Features.Set(saved);
        });
        var tab = Render(ui, ConnectionRoutes.List);
        const string weather = "[data-group=weather]";
        tab.WaitForElement($"{weather} .connections-group__count");
        showSample = !shownBefore;

        // Act
        await tab.InvokeAsync(() => Changes(ui).Publish(OwnerId,
            featuresChanged ? IIntegrationProviderFeatures.Changed : IUserProviders.Changed));

        // Assert
        tab.WaitForAssertion(() =>
        {
            Assert.Equal(showSample, tab.Find(weather).TextContent.Contains("Sample Weather Place"));
            Assert.Equal(count, tab.Find($"{weather} .connections-group__count").TextContent);
        });
    }

    [Fact]
    public async Task AFailedGroupOffersRetryWithoutHidingTheOthers()
    {
        // Arrange
        await using var ui = CreateContext(new FakeGroup("accounts", "Accounts", "Connect an account", [new("work", "Work", "Outlook")]) { Fail = true },
            new FakeGroup("places", "Places", "Save a place", [new("7", "Cabin", "Leavenworth")]));

        // Act
        var tab = Render(ui, ConnectionRoutes.List);

        // Assert
        Assert.Contains("Accounts are temporarily unavailable.", tab.Find("[data-group=accounts]").TextContent);
        Assert.Single(tab.FindAll("[data-group=places] .connections-group__rows li"));
    }

    [Fact]
    public async Task RetryingAFailedGroupShowsItsRows()
    {
        // Arrange
        var failing = new FakeGroup("accounts", "Accounts", "Connect an account", [new("work", "Work", "Outlook")]) { Fail = true };
        await using var ui = CreateContext(failing, new FakeGroup("places", "Places", "Save a place", [new("7", "Cabin", "Leavenworth")]));
        var tab = Render(ui, ConnectionRoutes.List);
        failing.Fail = false;

        // Act
        await tab.Find("[data-group=accounts] button").ClickAsync(new());

        // Assert
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll("[data-group=accounts] .connections-group__rows li")));
    }

    [Theory]
    [InlineData("connections", null, null, false)]
    [InlineData("connections/add", null, null, true)]
    [InlineData("connections/accounts", "accounts", null, false)]
    [InlineData("connections/accounts/work", "accounts", "work", false)]
    [InlineData("connections/accounts/add", "accounts", null, true)]
    [InlineData("connections/accounts/~YWRk", "accounts", "add", false)]
    [InlineData("connections/accounts/~QURE", "accounts", "ADD", false)]
    public void ConnectionRoutesRoundTripThroughPaneRoutesAndKeepTheirSettingsPaths(string path, string? group, string? item, bool add)
    {
        // Arrange
        var routes = new PaneRoutes([new ConnectionsPaneView(), new SettingsPaneView()]);
        var destination = group is null ? add ? ConnectionRoutes.Chooser : ConnectionRoutes.List
            : add ? ConnectionRoutes.Add(group)
            : item is null ? ConnectionRoutes.Group(group)
            : ConnectionRoutes.Item(group, item);

        // Act
        var href = routes.Href(destination);

        // Assert
        Assert.Equal("./" + path, href);
        Assert.Equal(destination, routes.Match(path));
        Assert.Equal("./" + path, ConnectionRoutes.Href(destination));
        Assert.Equal(destination, routes.Match("settings/" + path + "?accounts=connected"));
    }

    [Fact]
    public void AnEncodedAccountAliasRoundTripsAndOnlyConnectionsPathsMatch()
    {
        // Arrange
        var routes = new PaneRoutes([new ConnectionsPaneView(), new SettingsPaneView()]);
        var alias = ConnectionRoutes.Item("accounts", "a b/ü");

        // Act
        var href = routes.Href(alias)!;

        // Assert
        Assert.StartsWith("./connections/accounts/~", href);
        Assert.Equal(alias, routes.Match(href[2..]));
        Assert.Equal(alias, routes.Match("settings/" + href[2..]));
        Assert.Equal(ConnectionRoutes.Read(alias), ("accounts", new ConnectionSelection(ConnectionDetailKind.Row, "a b/ü")));
        foreach (var old in new[] { "settings/accounts", "settings/accounts/add", "settings/news", "settings/weather", "settings/weather/7",
            "settings/traffic-cameras", "settings/providers", "manage/connections", "manage/accounts" })
            Assert.Null(routes.Match(old));
        Assert.Equal(ConnectionRoutes.List, routes.Match("manage"));
        var service = ConnectionRoutes.Service("accounts", "fixture");
        Assert.Equal(service, routes.Match("connections/accounts/~s~fixture"));
        Assert.Equal(service, routes.Match("settings/connections/accounts/~s~fixture"));
        Assert.Equal("fixture", routes.Match("connections/accounts/fixture")?.ItemId);
    }

    private static BunitContext CreateContext(params FakeGroup[] groups) => CreateContext(groups, null);

    private static BunitContext CreateContext(IConnectionGroup[] groups, Action<TestCurrentUser>? configureUser,
        string environment = "Production")
    {
        var ui = new BunitContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        var host = Substitute.For<IHostEnvironment>();
        host.EnvironmentName.Returns(environment);
        var failures = Substitute.For<IPaneFailures>();
        failures.IsTransient(Arg.Any<Exception>()).Returns(call => call.Arg<Exception>() is TimeoutException);
        ui.Services.AddLogging()
            .AddSingleton(new PaneRoutes([new ConnectionsPaneView()]))
            .AddSingleton(failures)
            .AddSingleton(host)
            .AddSingleton(new ConnectionGroups(groups))
            .AddSingleton<IOwnerChanges>(new FakeOwnerChanges(OwnerId));
        if (configureUser is null)
            ui.AddCurrentUser(OwnerId);
        else
            ui.Services.AddCascadingValue<ITayOsUser>(services =>
            {
                var user = new TestCurrentUser(OwnerId, services);
                configureUser(user);
                return user;
            });
        return ui;
    }

    private sealed class Assistance : ServiceConnectionGroup
    {
        public override string Id => "assistance";
        public override string Title => "AI and assistance";
        public override string Icon => "A";
        public override bool ClaimsService(IntegrationProvider provider) => provider.Id is "copilot" or "embeddings";
    }

    private static IRenderedComponent<CascadingValue<PaneNavigation>> Render(BunitContext ui, PaneDestination destination,
        Action<PaneDestination>? navigate = null, string? confirmation = null) =>
        ui.Render<CascadingValue<PaneNavigation>>(parameters => parameters
            .Add(cascade => cascade.Value, new(destination,
                EventCallback.Factory.Create<PaneDestination>(new object(), target => navigate?.Invoke(target))))
            .AddChildContent<ConnectionsTab>(tab => tab.Add(component => component.Context,
                new PaneViewContext([], null, default, default) { ConnectionAddConfirmation = confirmation })));

    private sealed class FakeGroup(string id, string title, string? addLabel, IReadOnlyList<ConnectionRow> rows) : IConnectionGroup
    {
        public static readonly ChangeTopic Topic = ChangeTopic.Account();
        public bool HasSettings { get; init; }
        public bool Fail { get; set; }
        public IReadOnlyList<ConnectionRow> Rows { get; set; } = rows;
        public string Id => id;
        public string Title => title;
        public string Icon => title[..1];
        public IReadOnlyList<ChangeTopic> ChangeTopics => [Topic];
        public ConnectionDetail? AddAction => addLabel is null ? null : new(addLabel, [Owner("add", "Adding")]);
        public string? AddDescription { get; init; }
        public ConnectionDetail? GroupDetail => HasSettings ? new("Account settings", [Owner("settings", "Settings")]) : null;
        public IReadOnlyList<PaneControl> RowDetail(string itemId) => [Owner($"row-{itemId}", $"Row {itemId}")];

        public PaneDetailPresentation Presentation(ConnectionSelection selection) =>
            selection.Kind == ConnectionDetailKind.Row ? PaneDetailPresentation.TallSheet : PaneDetailPresentation.Sheet;

        public Task<ConnectionGroupRows> ReadAsync(ITayOsUser user, PaneViewContext context, CancellationToken ct) =>
            Fail ? Task.FromException<ConnectionGroupRows>(new TimeoutException()) : Task.FromResult(ConnectionGroupRows.Saved(Rows));

        private static PaneControl Owner(string id, string text) =>
            PaneControl.For<OwnerText, string>(id, PaneRegion.Detail, text);
    }

    private sealed class OwnerText : PaneControlComponent<string>
    {
        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "p");
            builder.AddAttribute(1, "data-owner", true);
            builder.AddContent(2, Model);
            builder.CloseElement();
        }
    }
}
