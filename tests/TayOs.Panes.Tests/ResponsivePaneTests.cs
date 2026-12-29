using Bunit;
using Microsoft.AspNetCore.Components;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Layout;
using Xunit;

namespace TayOs.Panes.Tests;

[Trait("Category", "Unit")]
public sealed class ResponsivePaneTests
{
    private const string Module = "./_content/TayOs.Panes/pane-layout.js";

    [Fact]
    public async Task NarrowPaneSwapsTheListForTheSelectedDetailAndBackRestoresIt()
    {
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openDetail", _ => true).SetResult(true);
        module.SetupVoid("focusDetail", _ => true).SetVoidResult();
        module.SetupVoid("restoreList", _ => true).SetVoidResult();
        module.Setup<bool>("hasSelection", _ => true).SetResult(true);
        var pane = Render(ui);

        await pane.Find("button[aria-label='Show starred']").ClickAsync(new());
        await pane.Find("button[aria-label='Open A very long synthetic item title that keeps going past the edge']").ClickAsync(new());

        var grid = pane.Find(".pane-layout__grid");
        Assert.Equal("detail", grid.GetAttribute("data-view"));
        Assert.Equal("true", grid.GetAttribute("data-list-detail"));
        Assert.Equal("Back to items", pane.Find(".pane-layout__detail > .pane-layout__back").TextContent);
        Assert.Equal("Details", pane.Find(".pane-layout__detail").GetAttribute("aria-label"));
        Assert.Contains("A very long synthetic item title", pane.Find(".pane-layout__detail").TextContent);
        Assert.Single(module.Invocations, invocation => invocation.Identifier == "openDetail");
        Assert.Single(module.Invocations, invocation => invocation.Identifier == "focusDetail");
        // The default presentation has no sheet, so every existing pane renders as before.
        Assert.Null(pane.Find(".pane-layout__detail").GetAttribute("data-sheet"));
        Assert.Empty(pane.FindAll(".pane-layout__detail .pane-layout__sheet-head"));

        await pane.Find(".pane-layout__back").ClickAsync(new());

        Assert.Equal("list", pane.Find(".pane-layout__grid").GetAttribute("data-view"));
        Assert.Empty(pane.FindAll(".pane-layout__back"));
        Assert.Single(module.Invocations, invocation => invocation.Identifier == "restoreList");
        // The controller still owns the filter and selection, so the list comes back as it was.
        Assert.Equal("Starred", pane.Find(".pane-layout__rail-summary").TextContent);
        Assert.Contains("A very long synthetic item title", pane.Find(".pane-layout__detail").TextContent);
    }

    [Fact]
    public async Task WidePaneKeepsListAndDetailSideBySideWithoutMovingFocus()
    {
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openDetail", _ => true).SetResult(false);
        var pane = Render(ui);

        await pane.Find("button[aria-label='Open Second item']").ClickAsync(new());

        Assert.Equal("list", pane.Find(".pane-layout__grid").GetAttribute("data-view"));
        Assert.Contains("First item", pane.Find(".pane-layout__main").TextContent);
        Assert.Contains("Second item", pane.Find(".pane-layout__detail").TextContent);
        Assert.Empty(pane.FindAll(".pane-layout__back"));
        Assert.DoesNotContain(module.Invocations, invocation => invocation.Identifier is "focusDetail" or "restoreList");
    }

    [Fact]
    public async Task RailToggleNamesTheCurrentViewAndControlsTheRail()
    {
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openRailSheet", _ => true).SetResult(false);
        var pane = Render(ui);

        var toggle = pane.Find(".pane-layout__rail-toggle");
        var rail = pane.Find(".pane-layout__rail");
        Assert.Equal("false", toggle.GetAttribute("aria-expanded"));
        Assert.Equal("false", rail.GetAttribute("data-open"));
        Assert.Equal(toggle.GetAttribute("aria-controls"), pane.Find(".pane-layout__rail-content").Id);
        Assert.Equal("Views and filters", pane.Find(".pane-layout__rail-label").TextContent);
        Assert.Equal("All", pane.Find(".pane-layout__rail-summary").TextContent);
        // The rail precedes the list so narrow panes reach views and filters before content.
        Assert.Equal(["pane-layout__bar", "pane-layout__rail", "pane-layout__main", "pane-layout__detail"],
            pane.Find(".pane-layout__grid").Children.Select(child => child.ClassList[0]).ToArray());

        await toggle.ClickAsync(new());

        Assert.Equal("true", pane.Find(".pane-layout__rail-toggle").GetAttribute("aria-expanded"));
        Assert.Equal("true", pane.Find(".pane-layout__rail").GetAttribute("data-open"));

        // A wider pane keeps the rail inline, so closing it needs no sheet to dismiss.
        await pane.Find(".pane-layout__rail-toggle").ClickAsync(new());

        Assert.Equal("false", pane.Find(".pane-layout__rail").GetAttribute("data-open"));
        Assert.Single(module.Invocations, invocation => invocation.Identifier == "openRailSheet");
        Assert.DoesNotContain(module.Invocations, invocation => invocation.Identifier == "closeRailSheet");
    }

    [Fact]
    public async Task NarrowPaneOpensTheRailAsASheetThatDoneCloses()
    {
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openRailSheet", _ => true).SetResult(true);
        module.SetupVoid("closeRailSheet", _ => true).SetVoidResult();
        var pane = Render(ui);

        await pane.Find(".pane-layout__rail-toggle").ClickAsync(new());

        Assert.Single(module.Invocations, invocation => invocation.Identifier == "openRailSheet");
        Assert.Equal("Views and filters", pane.Find(".pane-layout__rail-content .pane-layout__sheet-title").TextContent);
        Assert.Equal("true", pane.Find(".pane-layout__rail-toggle").GetAttribute("aria-expanded"));
        // The sheet isn't the inline rail, so the list never moves while it opens or closes.
        Assert.Equal("false", pane.Find(".pane-layout__rail").GetAttribute("data-open"));
        await pane.Find("button[aria-label='Show starred']").ClickAsync(new());
        // Choosing a filter keeps the sheet open until Done.
        Assert.Equal("true", pane.Find(".pane-layout__rail-toggle").GetAttribute("aria-expanded"));
        Assert.Equal("Starred", pane.Find(".pane-layout__rail-summary").TextContent);

        await pane.Find(".pane-layout__sheet-done").ClickAsync(new());

        Assert.Equal("false", pane.Find(".pane-layout__rail").GetAttribute("data-open"));
        Assert.Equal("false", pane.Find(".pane-layout__rail-toggle").GetAttribute("aria-expanded"));
        Assert.Single(module.Invocations, invocation => invocation.Identifier == "closeRailSheet");
        Assert.Contains("A very long synthetic item title", pane.Find(".pane-layout__main").TextContent);
    }

    [Fact]
    public async Task EscapeClosingTheSheetCollapsesTheRail()
    {
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openRailSheet", _ => true).SetResult(true);
        var pane = Render(ui);
        await pane.Find(".pane-layout__rail-toggle").ClickAsync(new());

        await pane.InvokeAsync(() => pane.FindComponent<PaneLayout>().Instance.RailSheetClosed());

        Assert.Equal("false", pane.Find(".pane-layout__rail-toggle").GetAttribute("aria-expanded"));
        // The script already hid the sheet and returned focus to the toggle.
        Assert.DoesNotContain(module.Invocations, invocation => invocation.Identifier == "closeRailSheet");
    }

    [Fact]
    public async Task PaneDroppingItsRailClosesAnOpenSheet()
    {
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openRailSheet", _ => true).SetResult(true);
        module.SetupVoid("closeRailSheet", _ => true).SetVoidResult();
        var pane = Render(ui);
        await pane.Find(".pane-layout__rail-toggle").ClickAsync(new());

        pane.Render(parameters => parameters.Add(test => test.NoRail, true));

        Assert.Empty(pane.FindAll(".pane-layout__rail"));
        pane.WaitForAssertion(() => Assert.Single(module.Invocations, invocation => invocation.Identifier == "closeRailSheet"));
    }

    [Theory]
    [InlineData(TestState.Loading, "loading")]
    [InlineData(TestState.Empty, "empty")]
    [InlineData(TestState.Error, "error")]
    public async Task StatesWithoutItemsShowOnlyTheirStateAndNeedNoDetail(TestState state, string kind)
    {
        await using var ui = new BunitContext();
        var pane = Render(ui, state);

        Assert.NotNull(pane.Find($".pane-layout__main .pane-state--{kind}"));
        Assert.Empty(pane.FindAll(".pane-layout__detail"));
        Assert.Equal("list", pane.Find(".pane-layout__grid").GetAttribute("data-view"));
        Assert.Null(pane.Find(".pane-layout__grid").GetAttribute("data-list-detail"));
        Assert.Empty(ui.JSInterop.Invocations);
    }

    [Fact]
    public async Task LosingTheDetailReturnsANarrowPaneToItsList()
    {
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openDetail", _ => true).SetResult(true);
        module.SetupVoid("focusDetail", _ => true).SetVoidResult();
        var pane = Render(ui);
        await pane.Find("button[aria-label='Open Second item']").ClickAsync(new());
        Assert.Equal("detail", pane.Find(".pane-layout__grid").GetAttribute("data-view"));

        pane.Render(parameters => parameters.Add(test => test.State, TestState.Error));

        Assert.Equal("list", pane.Find(".pane-layout__grid").GetAttribute("data-view"));
        Assert.NotNull(pane.Find(".pane-layout__main"));
    }

    [Fact]
    public async Task NarrowPaneReturnsToTheListWhenTheSelectedItemGoesAway()
    {
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openDetail", _ => true).SetResult(true);
        module.SetupVoid("focusDetail", _ => true).SetVoidResult();
        module.SetupVoid("restoreList", _ => true).SetVoidResult();
        var selection = module.Setup<bool>("hasSelection", _ => true);
        selection.SetResult(true);
        var pane = Render(ui);
        await pane.Find("button[aria-label='Open Second item']").ClickAsync(new());
        Assert.Equal("detail", pane.Find(".pane-layout__grid").GetAttribute("data-view"));

        selection.SetResult(false);
        pane.Render(parameters => parameters.Add(test => test.Forget, true));

        pane.WaitForAssertion(() => Assert.Equal("list", pane.Find(".pane-layout__grid").GetAttribute("data-view")));
        Assert.Single(module.Invocations, invocation => invocation.Identifier == "restoreList");
    }

    [Theory]
    [InlineData(PaneDetailPresentation.Sheet, "default")]
    [InlineData(PaneDetailPresentation.TallSheet, "tall")]
    public async Task NarrowPaneOpensTheDetailAsASheetOverTheListThatCloseDismisses(PaneDetailPresentation presentation, string kind)
    {
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        var open = module.Setup<bool>("openDetailSheet", _ => true);
        open.SetResult(true);
        module.SetupVoid("closeDetailSheet", _ => true).SetVoidResult();
        module.Setup<bool>("hasSelection", _ => true).SetResult(true);
        var pane = Render(ui, presentation: presentation);

        await pane.Find("button[aria-label='Open Second item']").ClickAsync(new());

        var opened = Assert.Single(module.Invocations, invocation => invocation.Identifier == "openDetailSheet");
        var title = pane.Find(".pane-layout__detail > .pane-layout__sheet-head > .pane-layout__sheet-title");
        Assert.Equal("Item details", title.TextContent);
        Assert.Equal(title.Id, opened.Arguments[2]);
        Assert.Equal("-1", title.GetAttribute("tabindex"));
        Assert.Equal(kind, pane.Find(".pane-layout__detail").GetAttribute("data-sheet"));
        // The list stays in place behind the sheet, with no back button to it.
        var grid = pane.Find(".pane-layout__grid");
        Assert.Equal("list", grid.GetAttribute("data-view"));
        Assert.Contains("First item", pane.Find(".pane-layout__main").TextContent);
        Assert.Empty(pane.FindAll(".pane-layout__back"));
        Assert.DoesNotContain(module.Invocations, invocation => invocation.Identifier is "openDetail" or "focusDetail");

        await pane.Find(".pane-layout__sheet-close").ClickAsync(new());

        Assert.Single(module.Invocations, invocation => invocation.Identifier == "closeDetailSheet");
        Assert.Equal(1, pane.Instance.Backs);
        Assert.Equal("list", pane.Find(".pane-layout__grid").GetAttribute("data-view"));
    }

    [Fact]
    public async Task OpeningTheDetailSheetClosesAnOpenRailSheetFirst()
    {
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openRailSheet", _ => true).SetResult(true);
        module.SetupVoid("closeRailSheet", _ => true).SetVoidResult();
        module.Setup<bool>("openDetailSheet", _ => true).SetResult(true);
        module.Setup<bool>("hasSelection", _ => true).SetResult(true);
        var pane = Render(ui, presentation: PaneDetailPresentation.Sheet);
        await pane.Find(".pane-layout__rail-toggle").ClickAsync(new());

        // For example, browser Forward selects an item while filters are open.
        await pane.Find("button[aria-label='Open Second item']").ClickAsync(new());

        pane.WaitForAssertion(() => Assert.Single(module.Invocations, invocation => invocation.Identifier == "openDetailSheet"));
        var calls = module.Invocations.Select(invocation => invocation.Identifier).ToList();
        Assert.True(calls.IndexOf("closeRailSheet") is >= 0 and var closed && closed < calls.IndexOf("openDetailSheet"));
        Assert.Equal("false", pane.Find(".pane-layout__rail-toggle").GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task WidePaneKeepsASheetPresentedDetailBesideTheList()
    {
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openDetailSheet", _ => true).SetResult(false);
        var pane = Render(ui, presentation: PaneDetailPresentation.Sheet);

        await pane.Find("button[aria-label='Open Second item']").ClickAsync(new());

        Assert.Equal("list", pane.Find(".pane-layout__grid").GetAttribute("data-view"));
        Assert.Contains("Second item", pane.Find(".pane-layout__detail").TextContent);
        Assert.Single(module.Invocations, invocation => invocation.Identifier == "openDetailSheet");
        Assert.DoesNotContain(module.Invocations, invocation => invocation.Identifier is "hasSelection" or "closeDetailSheet");
    }

    [Fact]
    public async Task EscapeOrATapOutsideTheDetailSheetGoesBack()
    {
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openDetailSheet", _ => true).SetResult(true);
        module.Setup<bool>("hasSelection", _ => true).SetResult(true);
        var pane = Render(ui, presentation: PaneDetailPresentation.Sheet);
        await pane.Find("button[aria-label='Open Second item']").ClickAsync(new());

        await pane.InvokeAsync(() => pane.FindComponent<PaneLayout>().Instance.DetailSheetClosed(dismissed: true));

        Assert.Equal(1, pane.Instance.Backs);
        // The script already hid the sheet and returned focus to the row that opened it.
        Assert.DoesNotContain(module.Invocations, invocation => invocation.Identifier == "closeDetailSheet");

        // Selecting again raises the sheet again.
        await pane.Find("button[aria-label='Open First item']").ClickAsync(new());
        Assert.Equal(2, module.Invocations.Count(invocation => invocation.Identifier == "openDetailSheet"));
    }

    [Fact]
    public async Task WideningThePaneClosesTheDetailSheetButKeepsTheSelection()
    {
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openDetailSheet", _ => true).SetResult(true);
        module.Setup<bool>("hasSelection", _ => true).SetResult(true);
        var pane = Render(ui, presentation: PaneDetailPresentation.Sheet);
        await pane.Find("button[aria-label='Open Second item']").ClickAsync(new());

        await pane.InvokeAsync(() => pane.FindComponent<PaneLayout>().Instance.DetailSheetClosed(dismissed: false));

        Assert.Equal(0, pane.Instance.Backs);
        Assert.Contains("Second item", pane.Find(".pane-layout__detail").TextContent);
    }

    [Fact]
    public async Task ClosingTheDetailFromThePaneClosesItsSheet()
    {
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openDetailSheet", _ => true).SetResult(true);
        module.SetupVoid("closeDetailSheet", _ => true).SetVoidResult();
        module.Setup<bool>("hasSelection", _ => true).SetResult(true);
        var pane = Render(ui, presentation: PaneDetailPresentation.Sheet);
        await pane.Find("button[aria-label='Open Second item']").ClickAsync(new());

        // For example, browser Back removes the selection from the URL.
        pane.Render(parameters => parameters.Add(test => test.Unlink, true));

        pane.WaitForAssertion(() => Assert.Single(module.Invocations, invocation => invocation.Identifier == "closeDetailSheet"));
        Assert.Equal(0, pane.Instance.Backs);
    }

    [Fact]
    public async Task DetailSheetClosesWhenTheSelectedItemGoesAway()
    {
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openDetailSheet", _ => true).SetResult(true);
        module.SetupVoid("closeDetailSheet", _ => true).SetVoidResult();
        var selection = module.Setup<bool>("hasSelection", _ => true);
        selection.SetResult(true);
        var pane = Render(ui, presentation: PaneDetailPresentation.Sheet);
        await pane.Find("button[aria-label='Open Second item']").ClickAsync(new());

        selection.SetResult(false);
        pane.Render(parameters => parameters.Add(test => test.Forget, true));

        pane.WaitForAssertion(() => Assert.Single(module.Invocations, invocation => invocation.Identifier == "closeDetailSheet"));
        Assert.Equal("list", pane.Find(".pane-layout__grid").GetAttribute("data-view"));
    }

    [Fact]
    public async Task DeepLinkToAnItemOpensItsSheet()
    {
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openDetailSheet", _ => true).SetResult(true);
        module.Setup<bool>("hasSelection", _ => true).SetResult(true);

        var pane = Render(ui, presentation: PaneDetailPresentation.Sheet, link: "Second item");

        pane.WaitForAssertion(() => Assert.Single(module.Invocations, invocation => invocation.Identifier == "openDetailSheet"));
        Assert.Contains("Second item", pane.Find(".pane-layout__detail").TextContent);
    }

    private static IRenderedComponent<ResponsiveTestPane> Render(BunitContext ui, TestState state = TestState.Ready,
        PaneDetailPresentation presentation = PaneDetailPresentation.Replace, string? link = null) =>
        ui.Render<ResponsiveTestPane>(parameters => parameters
            .Add(pane => pane.Title, "Items")
            .Add(pane => pane.Context, new PaneViewContext([], null, default, default))
            .Add(pane => pane.State, state)
            .Add(pane => pane.Presentation, presentation)
            .Add(pane => pane.Link, link));

    public enum TestState
    {
        Ready,
        Loading,
        Empty,
        Error,
    }

    public sealed class ResponsiveTestPane : ControlPane
    {
        private static readonly (string Title, bool Starred)[] Items =
        [
            ("First item", false),
            ("Second item", false),
            ("A very long synthetic item title that keeps going past the edge", true),
        ];

        private bool _starredOnly;
        private string? _selected;

        [Parameter] public TestState State { get; set; }
        [Parameter] public bool Forget { get; set; }
        [Parameter] public bool NoRail { get; set; }
        [Parameter] public bool Unlink { get; set; }
        [Parameter] public string? Link { get; set; }
        [Parameter] public PaneDetailPresentation Presentation { get; set; }

        public int Backs { get; private set; }

        protected override void OnInitialized()
        {
            if (Link is not null)
            {
                _selected = Link;
                ShowDetail();
            }
        }

        protected override void OnParametersSet()
        {
            if (Forget)
            {
                _selected = null;
            }
            if (Unlink)
            {
                _selected = null;
                CloseDetail();
            }
        }

        protected override PaneDetailPresentation DetailPresentation => Presentation;
        protected override string DetailLabel => Presentation == PaneDetailPresentation.Replace ? "Details" : "Item details";
        protected override EventCallback DetailBack => Handle(() =>
        {
            Backs++;
            return Task.CompletedTask;
        });

        protected override string RailSummary => _starredOnly ? "Starred" : "All";
        protected override string DetailBackLabel => "Back to items";

        protected override IEnumerable<PaneControl> DescribeControls()
        {
            if (!NoRail)
            {
                yield return new PaneButtonControl("all", PaneRegion.Rail, new("All", Handle(() => Filter(false)))
                {
                    AccessibleLabel = "Show all",
                });
                yield return new PaneButtonControl("starred", PaneRegion.Rail, new("Starred", Handle(() => Filter(true)))
                {
                    AccessibleLabel = "Show starred",
                });
            }
            switch (State)
            {
                case TestState.Loading:
                    yield return new PaneStateControl("loading", PaneRegion.Main, PaneStateKind.Loading, "Loading items…");
                    yield break;
                case TestState.Empty:
                    yield return new PaneStateControl("empty", PaneRegion.Main, PaneStateKind.Empty, "No items yet.");
                    yield break;
                case TestState.Error:
                    yield return new PaneStateControl("failed", PaneRegion.Main, PaneStateKind.Error, "Items couldn't be loaded.");
                    yield break;
            }

            var rows = Items.Where(item => !_starredOnly || item.Starred).Select(item => new PaneListRow(item.Title, item.Title,
                Actions: [new($"Open", Handle(() => Select(item.Title))) { AccessibleLabel = $"Open {item.Title}" }])).ToArray();
            yield return new PaneListControl("items", PaneRegion.Main, "Items", "items-heading", rows);
            yield return new PaneTextControl("detail", PaneRegion.Detail, _selected ?? "Select an item to see its details.");
        }

        private Task Filter(bool starredOnly)
        {
            _starredOnly = starredOnly;
            return Task.CompletedTask;
        }

        private Task Select(string title)
        {
            _selected = title;
            ShowDetail();
            return Task.CompletedTask;
        }
    }
}
