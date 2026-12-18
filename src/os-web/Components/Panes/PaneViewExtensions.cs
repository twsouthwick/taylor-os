using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.Calendar;
using TayOs.Components.Panes.Mail;
using TayOs.Components.Panes.Messages;
using TayOs.Components.Panes.News;
using TayOs.Components.Panes.Overview;
using TayOs.Components.Panes.Today;
using TayOs.Components.Panes.Workstreams;

namespace TayOs.Components.Panes;

internal static class PaneViewExtensions
{
    public static IServiceCollection AddPaneViews(this IServiceCollection services) =>
        services
            .AddPaneInputs()
            .AddPaneView<TodayPaneView>()
            .AddPaneView<CalendarPaneView>()
            .AddPaneView<OverviewPaneView>()
            .AddPaneView<MailPaneView>()
            .AddPaneView<NewsPaneView>()
            .AddPaneView<MessagesPaneView>()
            .AddPaneView<TasksPaneView>()
            .AddPaneView<AccountsPaneView>();
}
