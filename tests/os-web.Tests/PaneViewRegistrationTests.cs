using Bunit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Calendar;
using TayOs.Components;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.Agents;
using TayOs.Components.Panes.Calendar;
using TayOs.Components.Panes.Home;
using TayOs.Components.Panes.Media;
using TayOs.Components.Panes.Mail;
using TayOs.Components.Panes.Messages;
using TayOs.Components.Panes.News;
using TayOs.Components.Panes.Onboarding;
using TayOs.Components.Panes.Photos;
using TayOs.Components.Panes.Ski;
using TayOs.Components.Panes.Tasks;
using TayOs.Components.Panes.Today;
using TayOs.Components.Panes.Traffic;
using TayOs.Components.Panes.Weather;
using TayOs.Services.News;
using TayOs.Data;
using TayOs.Home;
using TayOs.Media;
using TayOs.Models;
using TayOs.Mountains;
using TayOs.Photos;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.Agents;
using TayOs.Tests.Infrastructure;
using TayOs.Tasks;
using TayOs.Traffic;
using TayOs.Weather;
using Xunit;
using QueuePaneView = TayOs.Components.Panes.Workstreams.TasksPaneView;
using QueueTab = TayOs.Components.Panes.Workstreams.TasksTab;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class PaneViewRegistrationTests
{
    [Fact]
    public void RegisteringPaneViewsRepeatedlyDoesNotDuplicateServicesOrPanes()
    {
        // Arrange
        var services = new ServiceCollection();
        AddModuleInputs(services, mail: true, calendar: true, news: true, agents: true, tasks: true);
        AddJob(services, HomeJobKinds.Refresh);

        services.AddPaneViews();

        // Act
        services.AddPaneViews();

        // Assert
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(PaneViewManager));
        Assert.All(
            services.Where(descriptor => descriptor.ServiceType == typeof(IPaneView)),
            descriptor => Assert.Equal(ServiceLifetime.Scoped, descriptor.Lifetime));
        Assert.Equal(
            [typeof(TodayPaneView), typeof(NewspaperPaneView), typeof(CustomPagePaneView), typeof(OnboardingPaneView), typeof(CalendarPaneView), typeof(TasksPaneView), typeof(HomePaneView), typeof(HomeDevicesPaneView), typeof(MailPaneView), typeof(NewsPaneView),
                typeof(MessagesPaneView), typeof(AgentsPaneView), typeof(QueuePaneView), typeof(TayOs.Components.Panes.Settings.ConnectionsPaneView),
                typeof(PagesPaneView), typeof(SettingsPaneView)],
            services
                .Where(descriptor => descriptor.ServiceType == typeof(IPaneView))
                .Select(descriptor => descriptor.ImplementationType)
                .ToArray());
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(ICopilotSessionsPaneSource)
            || descriptor.ServiceType == typeof(INewsDigestRuns) || descriptor.ServiceType == typeof(ITasksPaneInputs)
            || descriptor.ServiceType == typeof(IHomePaneInputs));
    }

    [Fact]
    public void PreservesHostOverridesWhenRegisteringPaneInputs()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(clock);

        // Act
        services.AddPaneViews();

        // Assert
        Assert.Same(clock, Assert.Single(services, descriptor => descriptor.ServiceType == typeof(TimeProvider)).ImplementationInstance);
    }

    [Fact]
    public async Task DashboardBindsPaneInputsToEachUsersDecoratedFeaturesWithoutResolvingAUserFromServices()
    {
        // Arrange
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Services.AddSingleton(TestAccountProviders.Settings());
        builder.AddDashboard();
        builder.Services.AddSingleton(new WeatherOptions { Enabled = true });
        var replacement = Substitute.For<ICalendarAgenda>();
        CalendarAccount[] accounts = [new("work", "Alice's calendar", null, [], null)];
        replacement.ReadAsync(default).Returns(accounts);
        builder.Services.AddSingleton(replacement);
        builder.TayOs.AddFeatureProvider<IUserFeatureContext, CalendarDecorator>(order: 10);
        await using var app = builder.Build();
        await using var scope = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var alice = TestUsers.Features(Guid.NewGuid());
        var bob = TestUsers.Features(Guid.NewGuid());
        alice.Features.Set(Substitute.For<ICalendarAgenda>());

        // Act
        await alice.AddLinkedFeaturesAsync(services);
        await bob.AddLinkedFeaturesAsync(services);
        var aliceCalendar = alice.Features.Get<ICalendarPaneSource>();
        var decoratedAccounts = aliceCalendar is null ? null : await aliceCalendar.ReadAsync(default);

        // Assert
        Assert.Contains(services.GetServices<IPaneView>(), pane => pane.Id == "weather");
        Assert.Null(services.GetService<IAccountsPaneSource>());
        Assert.NotNull(alice.Features.Get<IAccountsPaneSource>());
        Assert.NotNull(bob.Features.Get<IAccountsPaneSource>());
        Assert.NotSame(alice.Features.Get<IAccountsPaneSource>(), bob.Features.Get<IAccountsPaneSource>());
        Assert.IsAssignableFrom<ICalendarPaneSource>(aliceCalendar);
        Assert.Equal(accounts, decoratedAccounts);
        Assert.Null(bob.Features.Get<ICalendarPaneSource>());
    }

    private sealed class CalendarDecorator(ICalendarAgenda replacement) : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            if (context.Host.Features.Get<ICalendarAgenda>() is not null)
                context.Host.Features.Set(replacement);
            return next();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TrafficSettingsAndConnectionGroupFollowWeatherOnlyWithTheTrafficModule(bool traffic)
    {
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Configuration["Weather:AllowNonCommercialOpenMeteo"] = "true";
        builder.Services.AddLogging();
        builder.TayOs.AddWeather();
        if (traffic) builder.TayOs.AddTraffic();

        // Act
        builder.Services.AddPaneViews();

        using var provider = builder.Services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // Assert
        var sections = scope.ServiceProvider.GetServices<ISettingsSection>().Select(section => section.Id).ToArray();
        Assert.Equal(traffic ? ["accounts", "weather", "traffic-cameras"]
            : ["accounts", "weather"], sections);
        Assert.Equal(traffic ? ["accounts", "weather", "traffic-cameras", "assistance"] : ["accounts", "weather", "assistance"],
            scope.ServiceProvider.GetRequiredService<ConnectionGroups>().InOrder.Select(group => group.Id));
        var panes = scope.ServiceProvider.GetServices<IPaneView>().Where(pane => pane.Group == PaneGroup.Main).Select(pane => pane.Id);
        Assert.Equal(traffic ? ["get-started", "weather", "traffic"] : new[] { "get-started", "weather" }, panes);
        var trafficPane = scope.ServiceProvider.GetServices<IPaneView>().SingleOrDefault(pane => pane.Id == TrafficPaneView.PaneId);
        Assert.Equal(traffic, trafficPane is not null);
        if (trafficPane is not null)
            Assert.Equal(ConnectionRoutes.Add(TrafficCamerasSection.SectionId), trafficPane.SetupDestination);
    }

    [Fact]
    public async Task TrafficInputsAttachOnlyToUsersWithSavedCameras()
    {
        // Arrange
        using var services = new ServiceCollection().BuildServiceProvider();
        var without = TestUsers.Features(Guid.NewGuid());
        var with = TestUsers.Features(Guid.NewGuid());
        with.Features.Set(Substitute.For<ITrafficCameras>());

        // Act
        await new TrafficPaneInputs.Link().BindAsync(without, services);
        await new TrafficPaneInputs.Link().BindAsync(with, services);

        // Assert
        Assert.Null(without.Features.Get<ITrafficSettingsInputs>());
        Assert.Null(without.Features.Get<ITrafficPaneInputs>());
        Assert.NotNull(with.Features.Get<ITrafficSettingsInputs>());
        Assert.Same(with.Features.Get<ITrafficSettingsInputs>(), with.Features.Get<ITrafficPaneInputs>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheMediaPaneAndTodayCardFollowTheMediaModuleAndComeAfterHome(bool media)
    {
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddLogging();
        AddJob(builder.Services, HomeJobKinds.Refresh);
        if (media) builder.TayOs.AddMedia();

        // Act
        builder.Services.AddPaneViews();

        using var provider = builder.Services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // Assert
        var panes = scope.ServiceProvider.GetServices<IPaneView>().Select(pane => pane.Id).ToArray();
        var afterHome = panes.SkipWhile(id => id != HomeDevicesPaneView.PaneId).Skip(1).FirstOrDefault();
        Assert.Equal(media, afterHome == MediaPaneView.PaneId);
        Assert.Equal(media ? 1 : 0, panes.Count(id => id == MediaPaneView.PaneId));
        Assert.Equal(media, scope.ServiceProvider.GetRequiredService<PaneViewManager>().TodayControls()
            .Any(control => control.Id == "media-today"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThePhotosPaneFollowsThePhotosModuleAndComesAfterMedia(bool photos)
    {
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddLogging();
        AddJob(builder.Services, HomeJobKinds.Refresh);
        builder.TayOs.AddMedia();
        if (photos) builder.TayOs.AddPhotos();

        // Act
        builder.Services.AddPaneViews();

        using var provider = builder.Services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // Assert
        var panes = scope.ServiceProvider.GetServices<IPaneView>().Select(pane => pane.Id).ToArray();
        var afterMedia = panes.SkipWhile(id => id != MediaPaneView.PaneId).Skip(1).FirstOrDefault();
        Assert.Equal(photos, afterMedia == PhotosPaneView.PaneId);
        Assert.Equal(photos ? 1 : 0, panes.Count(id => id == PhotosPaneView.PaneId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SkiSettingsAndPaneFollowTrafficOnlyWithTheMountainsModule(bool mountains)
    {
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Configuration["Weather:AllowNonCommercialOpenMeteo"] = "true";
        builder.Services.AddLogging();
        builder.TayOs.AddWeather().AddTraffic();
        if (mountains) builder.TayOs.AddMountains();

        // Act
        builder.Services.AddPaneViews();

        using var provider = builder.Services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // Assert
        var sections = scope.ServiceProvider.GetServices<ISettingsSection>().Select(section => section.Id).ToArray();
        Assert.Equal(mountains ? ["accounts", "weather", "traffic-cameras", "ski-resorts"]
            : ["accounts", "weather", "traffic-cameras"], sections);
        Assert.Equal(mountains ? ["accounts", "weather", "traffic-cameras", "ski-resorts", "assistance"]
            : ["accounts", "weather", "traffic-cameras", "assistance"],
            scope.ServiceProvider.GetRequiredService<ConnectionGroups>().InOrder.Select(group => group.Id));
        var panes = scope.ServiceProvider.GetServices<IPaneView>().Where(pane => pane.Group == PaneGroup.Main).Select(pane => pane.Id);
        Assert.Equal(mountains ? ["get-started", "weather", "traffic", "ski"]
            : new[] { "get-started", "weather", "traffic" }, panes);
        var skiPane = scope.ServiceProvider.GetServices<IPaneView>().SingleOrDefault(pane => pane.Id == SkiPaneView.PaneId);
        Assert.Equal(mountains, skiPane is not null);
        Assert.Equal(mountains, scope.ServiceProvider.GetRequiredService<PaneViewManager>().TodayControls().Any(control => control.Id == "ski-today"));
        Assert.Equal(mountains ? 1 : 0, scope.ServiceProvider.GetServices<ITodaySourceRequirement>()
            .Count(source => !source.SuppliesNewspaper));
        if (skiPane is not null)
            Assert.Equal(ConnectionRoutes.Add(SkiResortsSection.SectionId), skiPane.SetupDestination);
        Assert.Equal(mountains, scope.ServiceProvider.GetServices<ISkiResortCardRegion>()
            .Any(region => region.Id == SkiNearbyCamerasRegion.RegionId));
    }

    [Fact]
    public void SkiCardsWithoutTrafficOmitNearbyCameras()
    {
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddLogging();
        builder.TayOs.AddMountains();

        // Act
        builder.Services.AddPaneViews();

        using var provider = builder.Services.BuildServiceProvider();

        // Assert
        Assert.DoesNotContain(provider.GetServices<ISkiResortCardRegion>(), region => region.Id == SkiNearbyCamerasRegion.RegionId);
    }

    [Fact]
    public async Task SkiInputsAttachOnlyToUsersWithSkiResorts()
    {
        // Arrange
        using var services = new ServiceCollection().BuildServiceProvider();
        var without = TestUsers.Features(Guid.NewGuid());
        var with = TestUsers.Features(Guid.NewGuid());
        with.Features.Set(Substitute.For<ISkiResorts>());

        // Act
        await new SkiPaneInputs.Link().BindAsync(without, services);
        await new SkiPaneInputs.Link().BindAsync(with, services);

        // Assert
        Assert.Null(without.Features.Get<ISkiSettingsInputs>());
        Assert.Null(without.Features.Get<ISkiPaneInputs>());
        Assert.NotNull(with.Features.Get<ISkiSettingsInputs>());
        Assert.Same(with.Features.Get<ISkiSettingsInputs>(), with.Features.Get<ISkiPaneInputs>());
    }

    [Theory]
    [InlineData(TayOs.Weather.TemperatureUnit.Fahrenheit, SkiElevationUnit.Feet)]
    [InlineData(TayOs.Weather.TemperatureUnit.Celsius, SkiElevationUnit.Metres)]
    [InlineData(null, null)]
    public async Task SkiElevationFollowsTheOwnersWeatherUnit(TayOs.Weather.TemperatureUnit? weather, SkiElevationUnit? expected)
    {
        // Arrange
        using var services = new ServiceCollection().BuildServiceProvider();
        var user = TestUsers.Features(Guid.NewGuid());
        user.Features.Set(Substitute.For<ISkiResorts>());
        var places = Substitute.For<IWeatherPlaces>();
        places.ReadUnitAsync(Arg.Any<CancellationToken>()).Returns(weather);
        user.Features.Set(places);

        await new SkiPaneInputs.Link().BindAsync(user, services);
        var inputs = user.Features.Get<ISkiPaneInputs>()!;

        // Act
        var unit = await inputs.ReadUnitAsync(default);

        // Assert
        Assert.Equal(expected, unit);
        Assert.Equal([IUserProviders.Changed, WeatherPaneView.PreferencesChanged], inputs.ReloadTopics);
    }

    [Fact]
    public async Task SkiSearchWithoutAPlaceSearchProviderIsUnregistered()
    {
        // Arrange
        using var services = new ServiceCollection().BuildServiceProvider();
        var user = TestUsers.Features(Guid.NewGuid());
        user.Features.Set(Substitute.For<ISkiResorts>());

        await new SkiPaneInputs.Link().BindAsync(user, services);
        var inputs = user.Features.Get<ISkiSettingsInputs>()!;

        // Act
        var status = await inputs.ReadSearchAsync(default);

        // Assert
        Assert.Equal(SkiPlaceSearchStatus.Unregistered, status);
        Assert.Equal([IUserProviders.Changed], user.Features.Get<ISkiPaneInputs>()!.ReloadTopics);
    }

    [Fact]
    public async Task SkiSearchRejectsQueriesWithoutAPlaceSearchProvider()
    {
        // Arrange
        using var services = new ServiceCollection().BuildServiceProvider();
        var user = TestUsers.Features(Guid.NewGuid());
        user.Features.Set(Substitute.For<ISkiResorts>());
        await new SkiPaneInputs.Link().BindAsync(user, services);
        var inputs = user.Features.Get<ISkiSettingsInputs>()!;

        // Act & Assert
        await Assert.ThrowsAsync<SkiPlaceSearchUnavailableException>(() => inputs.SearchAsync("Stevens", default));
    }

    [Fact]
    public async Task DisabledForecastsKeepWeatherSettingsWithoutRequiringPlaceSearch()
    {
        // Arrange
        using var services = new ServiceCollection().AddSingleton(new WeatherOptions())
            .AddSingleton(TimeProvider.System)
            .AddSingleton(Substitute.For<IOwnerChangePublisher>())
            .AddSingleton(Substitute.For<IPaneFailures>())
            .BuildServiceProvider();
        var user = TestUsers.Features(Guid.NewGuid());
        user.Features.Set(Substitute.For<IWeatherPlaces>());
        await new WeatherPaneInputs.Link().BindAsync(user, services);
        var settings = user.Features.Get<IWeatherSettingsInputs>()!;

        // Act
        var error = await Record.ExceptionAsync(() => settings.SearchAsync("Portland", default));

        // Assert
        Assert.Null(user.Features.Get<IWeatherPaneInputs>());
        Assert.IsAssignableFrom<IWeatherSettingsInputs>(settings);
        Assert.IsType<TayOs.Components.Panes.Weather.WeatherUnavailableException>(error);
    }

    [Fact]
    public async Task NewsDigestWithoutAnAgentsFeatureReportsThatTheDigestIsUnavailable()
    {
        // Arrange
        using var services = new ServiceCollection().BuildServiceProvider();
        var user = TestUsers.Features(Guid.NewGuid());
        user.Features.Set(Substitute.For<IUserNews>());
        await new NewsPaneInputs.Link().BindAsync(user, services);

        var pane = user.Features.Get<INewsDigestRuns>();

        // Act
        var result = await pane!.StartAsync(default);

        // Assert
        Assert.IsAssignableFrom<INewsDigestRuns>(pane);
        Assert.Null(result.Job);
        Assert.Contains("isn't available", result.Error);
    }

    [Theory]
    [InlineData(true, true, true, true, true, true)]
    [InlineData(true, false, false, false, false, false)]
    [InlineData(false, true, false, true, true, false)]
    [InlineData(false, false, true, false, false, true)]
    [InlineData(false, false, false, false, false, false)]
    public async Task ComposesTheHostTabsAndTodayCardsForEnabledFeatures(bool mail, bool calendar, bool weather, bool news, bool agents, bool tasks)
    {
        // Arrange
        await using var context = new BunitContext();
        context.AddDashboardShell();
        AddModuleInputs(context.Services, mail, calendar, news, agents, tasks);
        if (weather)
            context.Services.AddSingleton(new WeatherOptions { Enabled = true });
        var services = context.Services.AddPaneViews();
        var manager = context.Services.GetRequiredService<PaneViewManager>();

        // Today and Newspaper reach navigation as the owner's starter pages, not as registered panes.
        List<(string, string)> expectedTabs = [("get-started", "Get started")];
        if (weather) expectedTabs.Add(("weather", "Weather"));
        if (calendar) expectedTabs.Add(("calendar", "Calendar"));
        if (tasks) expectedTabs.Add(("tasks", "Tasks"));
        if (mail) expectedTabs.Add(("mail", "Mail"));
        if (news) expectedTabs.Add(("news", "News"));
        if (mail) expectedTabs.Add(("messages", "Messages"));
        (string, string, string?)[] expectedManage = [("agents", "Agents", null), ("workstreams", "Queue", null),
            ("connections", "Connections", null), ("pages", "Pages", null), ("settings", "Settings", null)];
        List<(string, PaneRegion)> expectedToday = [];
        if (weather) expectedToday.Add(("weather-today", PaneRegion.Side));
        if (tasks) expectedToday.Add(("tasks-today", PaneRegion.Side));
        if (mail) expectedToday.Add(("inbox-digest", PaneRegion.Side));
        List<Type> expectedSetup = [typeof(AccountsSection)];
        if (weather) expectedSetup.Add(typeof(WeatherPlacesSection));
        if (news) expectedSetup.Add(typeof(NewsSourcesSection));
        List<string> expectedGroups = ["Accounts"];
        if (weather) expectedGroups.Add("Weather places");
        if (news) expectedGroups.Add("News sources");
        expectedGroups.Add("AI and assistance");

        // Act
        var tabs = manager.Compose(new([], null, default, default));
        var shell = context.Render<DashboardShell>(parameters => parameters
            .Add(component => component.Tabs, tabs)
            .Add(component => component.ShowActivePane, false));

        // Assert
        Assert.Equal(expectedTabs, tabs.Where(tab => tab.Group == PaneGroup.Main).Select(tab => (tab.Id, tab.Title)));
        Assert.Equal(expectedManage,
            tabs.Where(tab => tab.Group == PaneGroup.Manage).Select(tab => (tab.Id, tab.Title, tab.TabGroup)));
        Assert.Equal(expectedTabs.Select(tab => tab.Item2).Concat(["Agents", "Queue", "Connections", "Pages", "Settings"]),
            shell.FindAll("nav[aria-label='Dashboard navigation'] a").Select(entry => entry.TextContent.Trim()));
        Assert.Equal("Settings", shell.Find("#pane-list a[href='./settings']").TextContent.Trim());
        Assert.Equal("Connections", shell.Find("#pane-list a[href='./connections']").TextContent.Trim());
        Assert.Equal("Pages", shell.Find("#pane-list a[href='./pages']").TextContent.Trim());
        Assert.Empty(shell.FindAll("#pane-list a[href='./manage']"));
        Assert.Equal(["Main panes", "Manage"],
            shell.FindAll("#pane-list > [role=group]").Select(group => group.GetAttribute("aria-label")));
        Assert.Equal("true", shell.Find("#pane-list [aria-label=Manage] > :first-child.pane-divider").GetAttribute("aria-hidden"));
        Assert.Equal("◷", tabs[0].Icon);

        Assert.Equal(news, context.Services.GetRequiredService<TodayPaneFeatures>().News);
        Assert.Equal(expectedToday, manager.TodayControls().Select(item => (item.Id, item.Region)));
        Assert.Equal(expectedSetup, services.Where(descriptor => descriptor.ServiceType == typeof(ISettingsSection))
            .Select(descriptor => descriptor.ImplementationType));
        Assert.Equal(expectedGroups, context.Services.GetServices<IConnectionGroup>().Select(group => group.Title));
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void WeatherPanesRespectTheModuleOptions(bool addWeather, bool allowOpenMeteo, bool expectedWeather)
    {
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Weather:AllowNonCommercialOpenMeteo"] = allowOpenMeteo.ToString()
        });
        builder.Services.AddLogging();
        if (addWeather) builder.TayOs.AddWeather();

        // Act
        builder.Services.AddPaneViews();
        builder.TayOs.AddPaneInputLinks();

        using var provider = builder.Services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // Assert
        var panes = scope.ServiceProvider.GetServices<IPaneView>().Where(pane => pane.Group != PaneGroup.RouteOnly).Select(pane => pane.Id);
        Assert.Equal(expectedWeather ? ["get-started", "weather", "agents", "workstreams", "connections", "pages", "settings"]
            : new[] { "get-started", "agents", "workstreams", "connections", "pages", "settings" }, panes);
        Assert.Equal(["today", "newspaper"], scope.ServiceProvider.GetServices<TayOs.Pages.PageTemplate>()
            .Where(template => template.IsStarter).Select(template => template.Id));
        Assert.Equal(addWeather, scope.ServiceProvider.GetServices<ISettingsSection>().Any(section => section is WeatherPlacesSection));
        Assert.Equal(addWeather, scope.ServiceProvider.GetRequiredService<ConnectionGroups>().InOrder.Any(group => group is WeatherConnections));
    }

    [Fact]
    public async Task ComposedPagesRenderTheirRegisteredPanes()
    {
        // Arrange
        await using var context = new BunitContext();
        AddModuleInputs(context.Services, mail: true, calendar: true, news: true, agents: true, tasks: true);
        context.Services.AddSingleton(new WeatherOptions { Enabled = true }).AddPaneViews();

        // Stub the controllers so this test exercises descriptor binding without starting pane-specific data loads.
        (string Id, Type Controller)[] expected =
        [
            ("today", typeof(TodayTab)),
            ("newspaper", typeof(NewspaperTab)),
            ("page", typeof(CustomPageTab)),
            ("get-started", typeof(OnboardingTab)),
            ("weather", typeof(WeatherTab)),
            ("calendar", typeof(CalendarTab)),
            ("tasks", typeof(TasksTab)),
            ("mail", typeof(MailTab)),
            ("news", typeof(NewsTab)),
            ("messages", typeof(MessagesTab)),
            ("agents", typeof(AgentsTab)),
            ("workstreams", typeof(QueueTab)),
            ("connections", typeof(TayOs.Components.Panes.Settings.ConnectionsTab)),
            ("pages", typeof(CustomPagesSettingsTab)),
            ("settings", typeof(TayOs.Components.Panes.Settings.SettingsTab)),
        ];
        foreach (var (id, controller) in expected)
            context.ComponentFactories.AddStub(type => type == controller, $"<p data-pane='{id}'></p>");

        // Act
        var tabs = context.Services.GetRequiredService<PaneViewManager>().Compose(new([], null, default, default));
        var renderedPanes = tabs.Select(tab =>
        {
            var page = tab.ControlPage;
            return context.Render(page.Content(page.Context)).FindAll($"[data-pane='{tab.Id}']").ToArray();
        }).ToArray();

        // Assert
        Assert.Equal(expected.Select(pane => pane.Id), tabs.Select(tab => tab.Id));
        Assert.All(renderedPanes, pane => Assert.Single(pane));
    }

    [Theory]
    [InlineData("weather/setup")]
    [InlineData("news/setup")]
    [InlineData("accounts")]
    [InlineData("accounts/add")]
    public void RetiredRoutesDoNotMatchEvenWhenTheirModulesAreEnabled(string path)
    {
        // Arrange
        using var context = new BunitContext();
        AddModuleInputs(context.Services, mail: true, calendar: true, news: true, agents: true, tasks: true);
        context.Services.AddSingleton(new WeatherOptions { Enabled = true }).AddPaneViews();
        var routes = context.Services.GetRequiredService<PaneRoutes>();

        // Act
        var destination = routes.Match(path);

        // Assert
        Assert.Null(destination);
    }

    [Theory]
    [InlineData("today")]
    [InlineData("newspaper")]
    public void StarterTemplatePathsStillOpenTheirPanes(string path)
    {
        // Arrange
        var services = new ServiceCollection();
        AddModuleInputs(services, mail: true, calendar: true, news: true, agents: true, tasks: true);
        services.AddLogging().AddSingleton(new WeatherOptions { Enabled = true }).AddPaneViews();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var routes = scope.ServiceProvider.GetRequiredService<PaneRoutes>();
        // Act
        var destination = routes.Match(path);
        var landingHref = routes.LandingHref(path);

        // Assert
        Assert.Equal(new PaneDestination(path), destination);
        Assert.Equal($"./{path}", landingHref);
        Assert.Contains(scope.ServiceProvider.GetServices<IPaneView>(),
            pane => pane is IPageTemplateView { Template.IsStarter: true } template && template.Id == path && template.Template.Id == path);
    }

    [Theory]
    [InlineData("queue", "Queue")]
    [InlineData("tasks", "Tasks")]
    [InlineData("settings", "Settings")]
    public async Task CanonicalPathOpensItsPaneEvenWhenItIsNotFirst(string path, string title)
    {
        // Arrange
        await using var context = new BunitContext();
        context.AddDashboardShell();
        AddTasksModule(context.Services);
        context.Services.AddPaneViews();
        var tabs = context.Services.GetRequiredService<PaneViewManager>().Compose(new([], null, default, default));
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(path);

        // Act
        var shell = context.Render<DashboardShell>(parameters => parameters
            .Add(component => component.Tabs, tabs.Skip(1).Append(tabs[0]).ToArray())
            .Add(component => component.ShowActivePane, false));

        // Assert
        Assert.Equal(title, shell.Find("nav [aria-current=true]").TextContent.Trim());
        Assert.Equal($"./{path}", shell.Find("nav [aria-current=true]").GetAttribute("href"));
    }

    private static void AddModuleInputs(IServiceCollection services, bool mail, bool calendar, bool news, bool agents, bool tasks)
    {
        if (mail)
        {
            AddJob(services, MailJobKinds.SyncInbox);
            AddJob(services, MailJobKinds.DigestMessages);
        }
        if (calendar) AddJob(services, CalendarJobKinds.SyncCalendar);
        if (news) AddJob(services, NewsJobKinds.RefreshNews);
        if (agents) AddJob(services, AgentJobKinds.Run);
        if (tasks) AddTasksModule(services);
    }

    private static void AddTasksModule(IServiceCollection services) => AddJob(services, TaskJobKinds.Refresh);

    private static void AddJob(IServiceCollection services, JobKind kind) =>
        services.AddJob<DashboardJobPayload, IJobHandler<DashboardJobPayload>>(kind);
}
