using Bunit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.AgentRuns;
using TayOs.Components.Panes.Calendar;
using TayOs.Components.Panes.CopilotSessions;
using TayOs.Components.Panes.Mail;
using TayOs.Components.Panes.Messages;
using TayOs.Components.Panes.News;
using TayOs.Components.Panes.Tasks;
using TayOs.Components.Panes.Today;
using TayOs.Components.Panes.Weather;
using TayOs.Services.News;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.Agents;
using TayOs.Tests.Infrastructure;
using TayOs.Tasks;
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
        var services = new ServiceCollection();
        AddModuleInputs(services, mail: true, calendar: true, news: true, agents: true, tasks: true);

        services.AddPaneViews();
        services.AddPaneViews();

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(PaneViewManager));
        Assert.All(
            services.Where(descriptor => descriptor.ServiceType == typeof(IPaneView)),
            descriptor => Assert.Equal(ServiceLifetime.Scoped, descriptor.Lifetime));
        Assert.Equal(
            [typeof(TodayPaneView), typeof(WeatherSetupUnavailableView), typeof(CalendarPaneView), typeof(TasksPaneView), typeof(MailPaneView), typeof(NewsPaneView),
                typeof(MessagesPaneView), typeof(AgentRunsPaneView), typeof(CopilotSessionsPaneView), typeof(QueuePaneView), typeof(AccountsPaneView)],
            services
                .Where(descriptor => descriptor.ServiceType == typeof(IPaneView))
                .Select(descriptor => descriptor.ImplementationType)
                .ToArray());
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(MailboxToolsFactory));
        Assert.Equal(typeof(CopilotSessionsPaneSource), Assert.Single(services, descriptor => descriptor.ServiceType == typeof(ICopilotSessionsPaneSource)).ImplementationType);
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(INewsSubscriptionStore));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(INewsDigestRuns));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(ITasksPaneInputs));
    }

    [Fact]
    public void PreservesHostOverridesWhenRegisteringPaneInputs()
    {
        var clock = new FakeTimeProvider();
        var inbox = Substitute.For<IMailPaneInbox>();
        var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton(inbox)
            .AddPaneViews();

        Assert.Same(clock, Assert.Single(services, descriptor => descriptor.ServiceType == typeof(TimeProvider)).ImplementationInstance);
        Assert.Same(inbox, Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IMailPaneInbox)).ImplementationInstance);
    }

    [Theory]
    [InlineData(true, true, true, true, true, true)]
    [InlineData(true, false, false, false, false, false)]
    [InlineData(false, true, false, true, true, false)]
    [InlineData(false, false, true, false, false, true)]
    [InlineData(false, false, false, false, false, false)]
    public async Task ComposesTheHostTabsAndTodayCardsForEnabledFeatures(bool mail, bool calendar, bool weather, bool news, bool agents, bool tasks)
    {
        await using var context = new BunitContext();
        context.AddDashboardShell();
        AddModuleInputs(context.Services, mail, calendar, news, agents, tasks);
        if (weather)
            context.Services.AddSingleton(new WeatherOptions { Enabled = true });
        var services = context.Services.AddPaneViews();
        var manager = context.Services.GetRequiredService<PaneViewManager>();
        var tabs = manager.Compose(new([], null, default, default));

        List<(string, string)> expectedTabs = [("today", "Today")];
        if (weather) expectedTabs.Add(("weather", "Weather"));
        if (calendar) expectedTabs.Add(("calendar", "Calendar"));
        if (tasks) expectedTabs.Add(("tasks", "Tasks"));
        if (mail) expectedTabs.Add(("mail", "Mail"));
        if (news) expectedTabs.Add(("news", "News"));
        if (mail) expectedTabs.Add(("messages", "Messages"));
        Assert.Equal(expectedTabs, tabs.Where(tab => tab.Group == PaneGroup.Main).Select(tab => (tab.Id, tab.Title)));
        List<(string, string, string?)> expectedManage = agents ? [("agent-runs", "Agent runs", "Agent activity")] : [];
        expectedManage.AddRange([("copilot-sessions", "Copilot sessions", "Agent activity"), ("workstreams", "Queue", null),
            ("accounts", "Accounts", null)]);
        Assert.Equal(expectedManage,
            tabs.Where(tab => tab.Group == PaneGroup.Manage).Select(tab => (tab.Id, tab.Title, tab.TabGroup)));
        var shell = context.Render<DashboardShell>(parameters => parameters
            .Add(component => component.Tabs, tabs)
            .Add(component => component.ShowActivePane, false));
        Assert.Equal(expectedTabs.Select(tab => tab.Item2).Concat(["Agent activity", "Queue", "Accounts"]),
            shell.FindAll("nav[aria-label='Dashboard navigation'] a").Select(entry => entry.TextContent.Trim()));
        Assert.Equal(["Main panes", "Manage"],
            shell.FindAll("#pane-list > [role=group]").Select(group => group.GetAttribute("aria-label")));
        Assert.Equal("true", shell.Find("#pane-list [aria-label=Manage] > :first-child.pane-divider").GetAttribute("aria-hidden"));
        Assert.Equal("◷", tabs[0].Icon);

        Assert.Equal(mail, services.Any(descriptor => descriptor.ServiceType == typeof(ITodayPaneInbox)));
        Assert.Equal(calendar, services.Any(descriptor => descriptor.ServiceType == typeof(ICalendarPaneSource)));
        Assert.Equal(weather, services.Any(descriptor => descriptor.ServiceType == typeof(IWeatherPaneInputs)));
        Assert.Equal(news, services.Any(descriptor => descriptor.ServiceType == typeof(INewsDigestRuns)));
        Assert.Equal(tasks, services.Any(descriptor => descriptor.ServiceType == typeof(ITasksPaneInputs)));
        Assert.Equal(news, context.Services.GetRequiredService<TodayPaneFeatures>().News);

        List<Type> expectedControllers = [typeof(TodayTab)];
        if (weather) expectedControllers.Add(typeof(WeatherTab));
        if (calendar) expectedControllers.Add(typeof(CalendarTab));
        if (tasks) expectedControllers.Add(typeof(TasksTab));
        if (mail) expectedControllers.Add(typeof(MailTab));
        if (news) expectedControllers.Add(typeof(NewsTab));
        if (mail) expectedControllers.Add(typeof(MessagesTab));
        if (agents) expectedControllers.Add(typeof(AgentRunsTab));
        expectedControllers.AddRange([typeof(CopilotSessionsTab), typeof(QueueTab), typeof(AccountsTab)]);
        Assert.Equal(expectedControllers, tabs.Where(tab => tab.Group != PaneGroup.RouteOnly).Select(tab => tab.ControlPage.ControllerType));
        List<(string, PaneRegion)> expectedToday = [];
        if (weather) expectedToday.Add(("weather-today", PaneRegion.Side));
        if (tasks) expectedToday.Add(("tasks-today", PaneRegion.Side));
        if (mail) expectedToday.Add(("inbox-digest", PaneRegion.Side));
        Assert.Equal(expectedToday, manager.TodayControls().Select(item => (item.Id, item.Region)));

        List<string> expectedSetup = [];
        if (weather) expectedSetup.Add("WeatherTodaySetup");
        if (news) expectedSetup.Add("NewsTodaySetup");
        expectedSetup.Add("AccountsTodaySetup");
        Assert.Equal(expectedSetup, services.Where(descriptor => descriptor.ServiceType == typeof(ITodaySetupSource))
            .Select(descriptor => descriptor.ImplementationType!.Name));
    }

    [Theory]
    [InlineData(false, true, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, true)]
    public async Task DashboardUsesWeatherModuleOptionsRegardlessOfRegistrationOrder(
        bool addWeather, bool allowOpenMeteo, bool dashboardLast, bool expectedWeather)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Weather:AllowNonCommercialOpenMeteo"] = allowOpenMeteo.ToString()
        });
        if (!dashboardLast) builder.AddDashboard();
        if (addWeather) builder.TayOs.AddWeather();
        if (dashboardLast) builder.AddDashboard();

        await using var app = builder.Build();
        await using var scope = app.Services.CreateAsyncScope();
        var panes = scope.ServiceProvider.GetServices<IPaneView>().Where(pane => pane.Group != PaneGroup.RouteOnly).Select(pane => pane.Id);
        Assert.Equal(expectedWeather ? ["today", "weather", "copilot-sessions", "workstreams", "accounts"]
            : new[] { "today", "copilot-sessions", "workstreams", "accounts" }, panes);
    }

    [Theory]
    [InlineData("weather/setup", "weather", "Add a weather place")]
    [InlineData("news/setup", "news", "Follow news sources")]
    public async Task DisabledSetupsOpenDirectlyWithoutAReaderOrNavigationEntry(string path, string reader, string heading)
    {
        await using var context = new BunitContext();
        context.AddDashboardShell();
        context.Services.AddPaneViews();
        var routes = context.Services.GetRequiredService<PaneRoutes>();
        Assert.Null(routes.Match(reader));
        Assert.Null(routes.Href(new PaneDestination(reader)));
        var destination = Assert.IsType<PaneDestination>(routes.Match(path));
        Assert.Equal($"./{path}", routes.Href(destination));

        context.Services.GetRequiredService<NavigationManager>().NavigateTo(path);
        var tabs = context.Services.GetRequiredService<PaneViewManager>().Compose(new([], null, default, default));
        var shell = context.Render<DashboardShell>(parameters => parameters.Add(component => component.Tabs, tabs));
        Assert.Equal(heading, shell.Find("h3[tabindex='-1']").TextContent);
        Assert.Contains("isn't enabled", shell.Find("[data-state=setup-unavailable]").TextContent);
        Assert.Equal("./", shell.Find("a.pane-setup-link").GetAttribute("href"));
        Assert.Empty(shell.FindAll($"nav a[href='./{reader}'], form"));
    }

    [Theory]
    [InlineData("today", "Today")]
    [InlineData("queue", "Queue")]
    [InlineData("tasks", "Tasks")]
    public async Task CanonicalPathOpensItsPaneEvenWhenItIsNotFirst(string path, string title)
    {
        await using var context = new BunitContext();
        context.AddDashboardShell();
        context.Services.AddSingleton(Substitute.For<ITaskSnapshots>());
        context.Services.AddPaneViews();
        var tabs = context.Services.GetRequiredService<PaneViewManager>().Compose(new([], null, default, default));
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(path);
        var shell = context.Render<DashboardShell>(parameters => parameters
            .Add(component => component.Tabs, tabs.Skip(1).Append(tabs[0]).ToArray())
            .Add(component => component.ShowActivePane, false));

        Assert.Equal(title, shell.Find("nav [aria-current=true]").TextContent.Trim());
        Assert.Equal($"./{path}", shell.Find("nav [aria-current=true]").GetAttribute("href"));
    }

    private static void AddModuleInputs(IServiceCollection services, bool mail, bool calendar, bool news, bool agents, bool tasks)
    {
        if (mail)
        {
            services.AddSingleton(Substitute.For<IMailInbox>());
            services.AddSingleton(Substitute.For<IMessageThreadSource>());
        }
        if (calendar) services.AddSingleton(Substitute.For<ICalendarAgenda>());
        if (news) services.AddSingleton(Substitute.For<INewsSubscriptionStore>());
        if (agents) services.AddSingleton(Substitute.For<IAgentRunHistory>());
        if (tasks) services.AddSingleton(Substitute.For<ITaskSnapshots>());
    }
}
