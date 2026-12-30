using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Layout;

namespace TayOs.Panes.Tests;

internal static class PaneControllerTestExtensions
{
    internal static void StubPaneShell(this BunitContext context, params string[] modelControls) =>
        context.ComponentFactories.AddStub<PaneControlShell>(parameters => builder =>
        {
            foreach (var control in parameters.Get(shell => shell.Controls))
            {
                if (!modelControls.Contains(control.Id))
                    continue;

                builder.OpenComponent<PaneControlContent>(0);
                builder.SetKey(control.Id);
                builder.AddComponentParameter(1, nameof(PaneControlContent.Control), control);
                builder.AddComponentParameter(2, nameof(PaneControlContent.Context), parameters.Get(shell => shell.Context));
                builder.CloseComponent();
            }
        });

    internal static IReadOnlyList<PaneControl> PaneControls(this IRenderedComponent<IComponent> pane) =>
        pane.FindComponent<Stub<PaneControlShell>>().Instance.Parameters.Get(shell => shell.Controls);

    internal static PaneControlShell Shell(this IRenderedComponent<IComponent> pane) =>
        pane.FindComponent<PaneControlShell>().Instance;

    internal static PaneRegion RegionOf(this IRenderedComponent<IComponent> pane, string controlId) =>
        Xunit.Assert.Single(pane.Shell().Controls, control => control.Id == controlId).Region;

    internal static TModel ControlModel<TControl, TModel>(this IRenderedComponent<IComponent> pane)
        where TControl : PaneControlComponent<TModel> =>
        pane.FindComponent<Stub<TControl>>().Instance.Parameters.Get(control => control.Model);
}
