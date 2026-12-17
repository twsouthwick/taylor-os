using Microsoft.Extensions.DependencyInjection;
using TayOs.Components;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

public sealed class PaneViewRegistrationTests
{
    [Fact]
    public void RegisteringPaneViewsRepeatedlyDoesNotDuplicateServicesOrPanes()
    {
        var services = new ServiceCollection();

        services.AddPaneView<MailPaneView>();
        services.AddPaneView<OverviewPaneView>();
        services.AddPaneView<MailPaneView>();

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(PaneViewManager));
        Assert.Equal(
            [typeof(MailPaneView), typeof(OverviewPaneView)],
            services
                .Where(descriptor => descriptor.ServiceType == typeof(IPaneView))
                .Select(descriptor => descriptor.ImplementationType)
                .ToArray());
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(MailboxSelectionStore));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(MailboxToolsFactory));
    }
}
