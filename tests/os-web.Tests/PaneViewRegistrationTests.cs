using Bunit;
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
using TayOs.Components.Panes.Today;
using TayOs.Components.Panes.Weather;
using TayOs.Components.Panes.Workstreams;
using TayOs.Services.News;
using TayOs.Data;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class PaneViewRegistrationTests
{
    [Fact]
    public void RegisteringPaneViewsRepeatedlyDoesNotDuplicateServicesOrPanes()
    {
        var services = new ServiceCollection();

        services.AddPaneViews();
        services.AddPaneViews();

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(PaneViewManager));
        Assert.All(
            services.Where(descriptor => descriptor.ServiceType == typeof(IPaneView)),
            descriptor => Assert.Equal(ServiceLifetime.Scoped, descriptor.Lifetime));
        Assert.Equal(
            [typeof(TodayPaneView), typeof(CalendarPaneView), typeof(MailPaneView), typeof(NewsPaneView),
                typeof(MessagesPaneView), typeof(AgentRunsPaneView), typeof(CopilotSessionsPaneView), typeof(TasksPaneView), typeof(AccountsPaneView)],
            services
                .Where(descriptor => descriptor.ServiceType == typeof(IPaneView))
                .Select(descriptor => descriptor.ImplementationType)
                .ToArray());
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(MailboxToolsFactory));
        Assert.Equal(typeof(CopilotSessionsPaneSource), Assert.Single(services, descriptor => descriptor.ServiceType == typeof(ICopilotSessionsPaneSource)).ImplementationType);
        // News inputs come from the module's AddNews(); the host adds only the digest start.
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(INewsSubscriptionStore));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(INewsDigestRuns));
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
    [InlineData(true, true, true, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, true)]
    [InlineData(false, false, true, false)]
    public async Task ComposesTheHostTabsAndTodayCardsForEnabledFeatures(bool mail, bool calendar, bool weather, bool news)
    {
        await using var context = new BunitContext();
        context.AddDashboardShell();
        var services = context.Services.AddPaneViews(includeMail: mail, includeCalendar: calendar, includeWeather: weather,
            includeNews: news);
        var manager = context.Services.GetRequiredService<PaneViewManager>();
        var tabs = manager.Compose(new([], null, default, default));

        List<(string, string)> expectedTabs = [("today", "Today")];
        if (weather) expectedTabs.Add(("weather", "Weather"));
        if (calendar) expectedTabs.Add(("calendar", "Calendar"));
        if (mail) expectedTabs.Add(("mail", "Mail"));
        if (news) expectedTabs.Add(("news", "News"));
        if (mail) expectedTabs.Add(("messages", "Messages"));
        Assert.Equal(expectedTabs, tabs.Where(tab => tab.Group == PaneGroup.Main).Select(tab => (tab.Id, tab.Title)));
        Assert.Equal(
            [("agent-runs", "Agent runs", "Agent activity"), ("copilot-sessions", "Copilot sessions", "Agent activity"),
                ("workstreams", "Queue", null), ("accounts", "Accounts", null)],
            tabs.Where(tab => tab.Group == PaneGroup.Manage).Select(tab => (tab.Id, tab.Title, tab.TabGroup)));
        var shell = context.Render<DashboardShell>(parameters => parameters
            .Add(component => component.Tabs, tabs)
            .Add(component => component.ShowActivePane, false));
        Assert.Equal(expectedTabs.Select(tab => tab.Item2).Concat(["Agent activity", "Queue", "Accounts"]),
            shell.FindAll("nav[aria-label='Dashboard navigation'] button").Select(entry => entry.TextContent.Trim()));
        Assert.Equal(["Main panes", "Manage"],
            shell.FindAll("#pane-list > [role=group]").Select(group => group.GetAttribute("aria-label")));
        Assert.Equal("true", shell.Find("#pane-list [aria-label=Manage] > :first-child.pane-divider").GetAttribute("aria-hidden"));
        Assert.Equal("◷", tabs[0].Icon);

        Assert.Equal(mail, services.Any(descriptor => descriptor.ServiceType == typeof(ITodayPaneInbox)));
        Assert.Equal(calendar, services.Any(descriptor => descriptor.ServiceType == typeof(ICalendarPaneSource)));
        Assert.Equal(weather, services.Any(descriptor => descriptor.ServiceType == typeof(IWeatherPaneInputs)));
        Assert.Equal(news, services.Any(descriptor => descriptor.ServiceType == typeof(INewsDigestRuns)));
        Assert.Equal(news, context.Services.GetRequiredService<TodayPaneFeatures>().News);

        List<Type> expectedControllers = [typeof(TodayTab)];
        if (weather) expectedControllers.Add(typeof(WeatherTab));
        if (calendar) expectedControllers.Add(typeof(CalendarTab));
        if (mail) expectedControllers.Add(typeof(MailTab));
        if (news) expectedControllers.Add(typeof(NewsTab));
        if (mail) expectedControllers.Add(typeof(MessagesTab));
        expectedControllers.AddRange([typeof(AgentRunsTab), typeof(CopilotSessionsTab), typeof(TasksTab), typeof(AccountsTab)]);
        Assert.Equal(expectedControllers, tabs.Select(tab => tab.ControlPage.ControllerType));
        List<(string, PaneRegion)> expectedToday = [];
        if (weather) expectedToday.Add(("weather-today", PaneRegion.Side));
        if (mail) expectedToday.Add(("inbox-digest", PaneRegion.Side));
        Assert.Equal(expectedToday, manager.TodayControls().Select(item => (item.Id, item.Region)));
    }

    [Fact]
    public async Task LegacyOverviewSelectionOpensTodayEvenWhenItIsNotFirst()
    {
        await using var context = new BunitContext();
        context.AddDashboardShell();
        context.Services.AddPaneViews(includeMail: false, includeCalendar: false);
        var tabs = context.Services.GetRequiredService<PaneViewManager>().Compose(new([], null, default, default));
        var shell = context.Render<DashboardShell>(parameters => parameters
            .Add(component => component.Tabs, new[] { tabs[1], tabs[0] })
            .Add(component => component.DefaultTabId, "overview")
            .Add(component => component.ShowActivePane, false));

        Assert.Equal("Today", shell.Find("nav [aria-current=true]").TextContent.Trim());
    }
}
