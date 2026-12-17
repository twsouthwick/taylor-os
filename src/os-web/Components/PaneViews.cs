using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Services;

namespace TayOs.Components;

internal sealed class TodayPaneView : PaneView<TodayTab>, IPaneView
{
    public override string Id => "today";
    public override string Title => "Today";
    public override string Icon => "◷";
}

internal sealed class OverviewPaneView : PaneView<OverviewTab>, IPaneView
{
    public override string Id => "overview";
    public override string Title => "Overview";
    public override string Icon => "◈";
}

internal sealed class MailPaneView : PaneView<MailTab>, IPaneView
{
    public override string Id => "mail";
    public override string Title => "Mail";
    public override string Icon => "✉";

    public static void RegisterServices(IServiceCollection services)
    {
        services.TryAddSingleton<MailboxOperationService>();
        services.TryAddSingleton<MailboxSelectionStore>();
        services.TryAddSingleton<MailboxToolsFactory>();
    }
}

internal sealed class TasksPaneView : PaneView<TasksTab>, IPaneView
{
    public override string Id => "workstreams";
    public override string Title => "Workstreams";
    public override string Icon => "✓";
}

internal sealed class AccountsPaneView : PaneView<AccountsTab>, IPaneView
{
    public override string Id => "accounts";
    public override string Title => "Accounts";
    public override string Icon => "◉";
}
