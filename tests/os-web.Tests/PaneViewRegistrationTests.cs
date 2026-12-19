using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.Calendar;
using TayOs.Components.Panes.CopilotSessions;
using TayOs.Components.Panes.Mail;
using TayOs.Components.Panes.Messages;
using TayOs.Components.Panes.News;
using TayOs.Components.Panes.Overview;
using TayOs.Components.Panes.Today;
using TayOs.Components.Panes.Workstreams;
using TayOs.Services.News;
using TayOs.Data;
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
            [typeof(TodayPaneView), typeof(CalendarPaneView), typeof(OverviewPaneView), typeof(MailPaneView), typeof(NewsPaneView),
                typeof(MessagesPaneView), typeof(TasksPaneView), typeof(CopilotSessionsPaneView), typeof(AccountsPaneView)],
            services
                .Where(descriptor => descriptor.ServiceType == typeof(IPaneView))
                .Select(descriptor => descriptor.ImplementationType)
                .ToArray());
        Assert.Equal(typeof(MailboxOperationService), Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IMailboxOperationStore)).ImplementationType);
        Assert.Equal(typeof(MailboxSelectionStore), Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IMailboxSelectionStore)).ImplementationType);
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(MailboxToolsFactory));
        Assert.Equal(typeof(CopilotSessionsPaneSource), Assert.Single(services, descriptor => descriptor.ServiceType == typeof(ICopilotSessionsPaneSource)).ImplementationType);
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(PublicHttpFetcher));
        var subscriptions = Assert.Single(services, descriptor => descriptor.ServiceType == typeof(INewsSubscriptionStore));
        Assert.Equal(typeof(NewsSubscriptions), subscriptions.ImplementationType);
        Assert.Equal(ServiceLifetime.Scoped, subscriptions.Lifetime);
    }

    [Fact]
    public void PreservesHostOverridesWhenRegisteringPaneInputs()
    {
        var clock = new FakeTimeProvider();
        var browser = Substitute.For<INewsBrowserWorker>();
        var inbox = Substitute.For<IMailPaneInbox>();
        var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton(browser)
            .AddSingleton(inbox)
            .AddPaneViews();

        Assert.Same(clock, Assert.Single(services, descriptor => descriptor.ServiceType == typeof(TimeProvider)).ImplementationInstance);
        Assert.Same(browser, Assert.Single(services, descriptor => descriptor.ServiceType == typeof(INewsBrowserWorker)).ImplementationInstance);
        Assert.Same(inbox, Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IMailPaneInbox)).ImplementationInstance);
    }

    [Fact]
    public void ComposesTheHostTabsInDashboardOrder()
    {
        var services = new ServiceCollection().AddPaneViews();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var tabs = scope.ServiceProvider.GetRequiredService<PaneViewManager>().Compose(new([], null, default, default));

        Assert.Equal(
            [("today", "Today"), ("calendar", "Calendar"), ("overview", "Overview"), ("mail", "Mail"), ("news", "News"), ("messages", "Messages"),
                ("workstreams", "Workstreams"), ("copilot-sessions", "Copilot sessions"), ("accounts", "Accounts")],
            tabs.Select(tab => (tab.Id, tab.Title)).ToArray());

        Assert.Equal([("today-now-next", TodayItemPlacement.Top), ("today-needs-you", TodayItemPlacement.Primary),
                ("today-agenda", TodayItemPlacement.Main), ("inbox-digest", TodayItemPlacement.Side)],
            scope.ServiceProvider.GetRequiredService<PaneViewManager>().TodayItems().Select(item => (item.Id, item.Placement)).ToArray());
    }
}
