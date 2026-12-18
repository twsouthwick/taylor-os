using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.Calendar;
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
                typeof(MessagesPaneView), typeof(TasksPaneView), typeof(AccountsPaneView)],
            services
                .Where(descriptor => descriptor.ServiceType == typeof(IPaneView))
                .Select(descriptor => descriptor.ImplementationType)
                .ToArray());
        Assert.Equal(typeof(MailboxOperationService), Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IMailboxOperationStore)).ImplementationType);
        Assert.Equal(typeof(MailboxSelectionStore), Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IMailboxSelectionStore)).ImplementationType);
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(MailboxToolsFactory));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(PublicHttpFetcher));
        Assert.Equal(typeof(NewsSubscriptions), Assert.Single(services, descriptor => descriptor.ServiceType == typeof(INewsSubscriptionStore)).ImplementationType);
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
                ("workstreams", "Workstreams"), ("accounts", "Accounts")],
            tabs.Select(tab => (tab.Id, tab.Title)).ToArray());
    }
}
