using AngleSharp.Dom;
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

    // The shell renders a region's visible controls by Order, keeping declaration order for ties.
    internal static IReadOnlyList<string> RegionControlIds(this IRenderedComponent<IComponent> pane, PaneRegion region) =>
        pane.Shell().Controls.Where(control => control.Region == region && control.Visible).OrderBy(control => control.Order)
            .Select(control => control.Id).ToArray();

    internal static TModel ControlModel<TControl, TModel>(this IRenderedComponent<IComponent> pane)
        where TControl : PaneControlComponent<TModel> =>
        pane.FindComponent<Stub<TControl>>().Instance.Parameters.Get(control => control.Model);

    // A rail is the pane's navigation landmark: each entry is a button in a list item, its text first and any count after it.
    internal static IReadOnlyList<IElement> RailItems<TComponent>(this IRenderedComponent<TComponent> pane)
        where TComponent : IComponent =>
        pane.FindAll("nav li > button");

    internal static IReadOnlyList<IElement> RailItems(this IElement root) =>
        root.QuerySelectorAll("li > button").ToArray();

    internal static IElement RailItem<TComponent>(this IRenderedComponent<TComponent> pane, string text)
        where TComponent : IComponent =>
        Xunit.Assert.Single(pane.RailItems(), item => item.RailText() == text);

    internal static IElement SelectedRailItem<TComponent>(this IRenderedComponent<TComponent> pane)
        where TComponent : IComponent =>
        pane.Find("nav li > button[aria-current=page]");

    // A detail is an article named after the selected item, headed by its title.
    internal static IElement DetailArticle<TComponent>(this IRenderedComponent<TComponent> pane)
        where TComponent : IComponent =>
        pane.Find("article[aria-label]");

    internal static IElement DetailHeading<TComponent>(this IRenderedComponent<TComponent> pane)
        where TComponent : IComponent =>
        pane.Find("article[aria-label] > header > h3");

    internal static IElement DetailHeader<TComponent>(this IRenderedComponent<TComponent> pane)
        where TComponent : IComponent =>
        pane.Find("article[aria-label] > header");

    internal static Task GoBackAsync(this IRenderedComponent<IComponent> pane) =>
        pane.InvokeAsync(() => pane.Shell().DetailBack.InvokeAsync());

    internal static string RailText(this IElement item) => item.Children[0].TextContent;

    internal static string? RailCount(this IElement item) => item.Children.Length > 1 ? item.Children[1].TextContent : null;

    internal static string? RailCountLabel(this IElement item) =>
        item.Children.Length > 1 ? item.Children[1].GetAttribute("aria-label") : null;
}
