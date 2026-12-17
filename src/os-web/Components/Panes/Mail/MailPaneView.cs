using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;

namespace TayOs.Components.Panes.Mail;

internal sealed class MailPaneView : PaneView<MailTab>, IPaneView
{
    public override string Id => "mail";
    public override string Title => "Mail";
    public override string Icon => "✉";

    public static void RegisterServices(IServiceCollection services)
    {
        services.TryAddSingleton<IMailboxOperationStore, MailboxOperationService>();
        services.TryAddSingleton<IMailboxSelectionStore, MailboxSelectionStore>();
        services.TryAddSingleton<MailboxToolsFactory>();
    }
}
