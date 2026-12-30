global using BunitContext = TayOs.Panes.Tests.PaneTestContext;

using TayOs.Components.Panes;

namespace TayOs.Panes.Tests;

internal sealed class PaneTestContext : Bunit.BunitContext
{
    public PaneTestContext() => Services.AddCardActionHandlerResolver();
}
