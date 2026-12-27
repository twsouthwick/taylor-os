using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Components;
using TayOs.Components.Panes;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Tests.Infrastructure;

internal static class DashboardTestSetup
{
    public static BunitJSModuleInterop AddDashboardShell(this BunitContext ui, bool narrow = false, bool collapsed = false)
    {
        ui.Services.TryAddSingleton(TimeProvider.System);
        ui.Services.TryAddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        ui.Services.TryAddSingleton<IPaneFailures>(NSubstitute.Substitute.For<IPaneFailures>());
        ui.Services.AddPaneNotifications();
        ui.SetupCardPreferences();
        // Panes lay out wide, keeping list and detail side by side.
        ui.JSInterop.SetupModule("./_content/TayOs.Panes/pane-layout.js").Setup<bool>("openDetail", _ => true).SetResult(false);
        ui.JSInterop.SetupModule("./_content/TayOs.Panes/settings.js")
            .SetupModule("connect", _ => true).SetupVoid("disconnect").SetVoidResult();
        ui.JSInterop.SetupVoid("Blazor._internal.domWrapper.focus", _ => true).SetVoidResult();
        var module = ui.JSInterop.SetupModule("./dashboard-navigation.js");
        var client = module.SetupModule("connect", _ => true);
        client.Setup<DashboardShell.NavigationPreferences>("read").SetResult(new(narrow, collapsed));
        client.SetupVoid("save", _ => true).SetVoidResult();
        client.SetupVoid("scrollToStart", _ => true).SetVoidResult();
        client.SetupVoid("disconnect").SetVoidResult();
        return client;
    }

    public static void SetupCardPreferences(this BunitContext ui)
    {
        ui.JSInterop.Setup<string?>("localStorage.getItem", call => call.Arguments[0] is string key &&
            key.StartsWith("tayos.dashboard.disclosure.", StringComparison.Ordinal)).SetResult(null);
    }
}
