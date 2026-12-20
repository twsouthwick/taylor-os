using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Components;
using TayOs.Components.Panes;

namespace TayOs.Tests.Infrastructure;

internal static class DashboardTestSetup
{
    public static BunitJSModuleInterop AddDashboardShell(this BunitContext ui, bool narrow = false, bool collapsed = false)
    {
        ui.Services.TryAddSingleton(TimeProvider.System);
        ui.Services.AddPaneNotifications();
        var module = ui.JSInterop.SetupModule("./dashboard-navigation.js");
        var client = module.SetupModule("connect", _ => true);
        client.Setup<DashboardShell.NavigationPreferences>("read").SetResult(new(narrow, collapsed));
        client.SetupVoid("save", _ => true).SetVoidResult();
        client.SetupVoid("disconnect").SetVoidResult();
        return client;
    }
}
