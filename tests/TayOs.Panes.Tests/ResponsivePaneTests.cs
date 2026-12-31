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
    public async Task NarrowPaneSwapsTheListForTheSelectedDetail()
    {
        // Arrange
        await using var ui = new BunitContext();
        var module = SetupNarrowDetail(ui);
        var pane = Render(ui);
        await pane.Find("button[aria-label='Show starred']").ClickAsync(new());

        // Act
        await pane.Find("button[aria-label='Open A very long synthetic item title that keeps going past the edge']").ClickAsync(new());

        // Assert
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
    }

    [Fact]
    public async Task NarrowPaneSwapsTheListForTheSelectedDetailAndBackRestoresIt()
    {
        // Arrange
        await using var ui = new BunitContext();
        var module = SetupNarrowDetail(ui);
        var pane = Render(ui);
        await pane.Find("button[aria-label='Show starred']").ClickAsync(new());
        await pane.Find("button[aria-label='Open A very long synthetic item title that keeps going past the edge']").ClickAsync(new());

        // Act
        await pane.Find(".pane-layout__back").ClickAsync(new());

        // Assert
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
        // Arrange
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openDetail", _ => true).SetResult(false);
        var pane = Render(ui);

        // Act
        await pane.Find("button[aria-label='Open Second item']").ClickAsync(new());

        // Assert
        Assert.Equal("list", pane.Find(".pane-layout__grid").GetAttribute("data-view"));
        Assert.Contains("First item", pane.Find(".pane-layout__main").TextContent);
        Assert.Contains("Second item", pane.Find(".pane-layout__detail").TextContent);
        Assert.Empty(pane.FindAll(".pane-layout__back"));
        Assert.DoesNotContain(module.Invocations, invocation => invocation.Identifier is "focusDetail" or "restoreList");
    }

    [Fact]
    public async Task RailToggleNamesTheCurrentViewAndControlsTheRail()
    {
        // Arrange
        await using var ui = new BunitContext();
        ui.JSInterop.SetupModule(Module).Setup<bool>("openRailSheet", _ => true).SetResult(false);

        // Act
        var pane = Render(ui);

        // Assert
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
    }

    [Fact]
    public async Task RailToggleOpensTheRailInlineOnAWidePane()
    {
        // Arrange
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openRailSheet", _ => true).SetResult(false);
        var pane = Render(ui);

        // Act
        await pane.Find(".pane-layout__rail-toggle").ClickAsync(new());

        // Assert
        Assert.Equal("true", pane.Find(".pane-layout__rail-toggle").GetAttribute("aria-expanded"));
        Assert.Equal("true", pane.Find(".pane-layout__rail").GetAttribute("data-open"));
        Assert.Single(module.Invocations, invocation => invocation.Identifier == "openRailSheet");
    }

    [Fact]
    public async Task ClosingTheInlineRailNeedsNoSheetToDismiss()
    {
        // Arrange
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openRailSheet", _ => true).SetResult(false);
        var pane = Render(ui);
        await pane.Find(".pane-layout__rail-toggle").ClickAsync(new());

        // Act
        await pane.Find(".pane-layout__rail-toggle").ClickAsync(new());

        // Assert
        Assert.Equal("false", pane.Find(".pane-layout__rail").GetAttribute("data-open"));
        Assert.Single(module.Invocations, invocation => invocation.Identifier == "openRailSheet");
        Assert.DoesNotContain(module.Invocations, invocation => invocation.Identifier == "closeRailSheet");
    }

    [Fact]
    public async Task NarrowPaneOpensTheRailAsASheet()
    {
        // Arrange
        await using var ui = new BunitContext();
        var module = SetupNarrowRail(ui);
        var pane = Render(ui);

        // Act
        await pane.Find(".pane-layout__rail-toggle").ClickAsync(new());

        // Assert
        Assert.Single(module.Invocations, invocation => invocation.Identifier == "openRailSheet");
        Assert.Equal("Views and filters", pane.Find(".pane-layout__rail-content .pane-layout__sheet-title").TextContent);
        Assert.Equal("true", pane.Find(".pane-layout__rail-toggle").GetAttribute("aria-expanded"));
        // The sheet isn't the inline rail, so the list never moves while it opens or closes.
        Assert.Equal("false", pane.Find(".pane-layout__rail").GetAttribute("data-open"));
    }

    [Fact]
    public async Task ChoosingAFilterKeepsTheRailSheetOpenUntilDone()
    {
        // Arrange
        await using var ui = new BunitContext();
        SetupNarrowRail(ui);
        var pane = Render(ui);
        await pane.Find(".pane-layout__rail-toggle").ClickAsync(new());

        // Act
        await pane.Find("button[aria-label='Show starred']").ClickAsync(new());

        // Assert
        Assert.Equal("true", pane.Find(".pane-layout__rail-toggle").GetAttribute("aria-expanded"));
        Assert.Equal("Starred", pane.Find(".pane-layout__rail-summary").TextContent);
    }

    [Fact]
    public async Task NarrowPaneOpensTheRailAsASheetThatDoneCloses()
    {
        // Arrange
        await using var ui = new BunitContext();
        var module = SetupNarrowRail(ui);
        var pane = Render(ui);
        await pane.Find(".pane-layout__rail-toggle").ClickAsync(new());
        await pane.Find("button[aria-label='Show starred']").ClickAsync(new());

        // Act
        await pane.Find(".pane-layout__sheet-done").ClickAsync(new());

        // Assert
        Assert.Equal("false", pane.Find(".pane-layout__rail").GetAttribute("data-open"));
        Assert.Equal("false", pane.Find(".pane-layout__rail-toggle").GetAttribute("aria-expanded"));
        Assert.Single(module.Invocations, invocation => invocation.Identifier == "closeRailSheet");
        Assert.Contains("A very long synthetic item title", pane.Find(".pane-layout__main").TextContent);
    }

    [Fact]
    public async Task EscapeClosingTheSheetCollapsesTheRail()
    {
        // Arrange
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openRailSheet", _ => true).SetResult(true);
        var pane = Render(ui);
        await pane.Find(".pane-layout__rail-toggle").ClickAsync(new());

        // Act
        await pane.InvokeAsync(() => pane.FindComponent<PaneLayout>().Instance.RailSheetClosed());

        // Assert
        Assert.Equal("false", pane.Find(".pane-layout__rail-toggle").GetAttribute("aria-expanded"));
        // The script already hid the sheet and returned focus to the toggle.
        Assert.DoesNotContain(module.Invocations, invocation => invocation.Identifier == "closeRailSheet");
    }

    [Fact]
    public async Task PaneDroppingItsRailClosesAnOpenSheet()
    {
        // Arrange
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openRailSheet", _ => true).SetResult(true);
        module.SetupVoid("closeRailSheet", _ => true).SetVoidResult();
        var pane = Render(ui);
        await pane.Find(".pane-layout__rail-toggle").ClickAsync(new());

        // Act
        pane.Render(parameters => parameters.Add(test => test.NoRail, true));

        // Assert
        Assert.Empty(pane.FindAll(".pane-layout__rail"));
        pane.WaitForAssertion(() => Assert.Single(module.Invocations, invocation => invocation.Identifier == "closeRailSheet"));
    }

    [Theory]
    [InlineData(TestState.Loading, "loading")]
    [InlineData(TestState.Empty, "empty")]
    [InlineData(TestState.Error, "error")]
    public async Task StatesWithoutItemsShowOnlyTheirStateAndNeedNoDetail(TestState state, string kind)
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var pane = Render(ui, state);

        // Assert
        Assert.NotNull(pane.Find($".pane-layout__main .pane-state--{kind}"));
        Assert.Empty(pane.FindAll(".pane-layout__detail"));
        Assert.Equal("list", pane.Find(".pane-layout__grid").GetAttribute("data-view"));
        Assert.Null(pane.Find(".pane-layout__grid").GetAttribute("data-list-detail"));
        Assert.Empty(ui.JSInterop.Invocations);
    }

    [Fact]
    public async Task LosingTheDetailReturnsANarrowPaneToItsList()
    {
        // Arrange
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openDetail", _ => true).SetResult(true);
        module.SetupVoid("focusDetail", _ => true).SetVoidResult();
        var pane = Render(ui);
        await pane.Find("button[aria-label='Open Second item']").ClickAsync(new());

        // Act
        var originalView = pane.Find(".pane-layout__grid").GetAttribute("data-view");
        pane.Render(parameters => parameters.Add(test => test.State, TestState.Error));

        // Assert
        Assert.Equal("detail", originalView);
        Assert.Equal("list", pane.Find(".pane-layout__grid").GetAttribute("data-view"));
        Assert.NotNull(pane.Find(".pane-layout__main"));
    }

    [Fact]
    public async Task NarrowPaneReturnsToTheListWhenTheSelectedItemGoesAway()
    {
        // Arrange
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openDetail", _ => true).SetResult(true);
        module.SetupVoid("focusDetail", _ => true).SetVoidResult();
        module.SetupVoid("restoreList", _ => true).SetVoidResult();
        var selection = module.Setup<bool>("hasSelection", _ => true);
        selection.SetResult(true);
        var pane = Render(ui);
        await pane.Find("button[aria-label='Open Second item']").ClickAsync(new());

        // Act
        var originalView = pane.Find(".pane-layout__grid").GetAttribute("data-view");
        selection.SetResult(false);
        pane.Render(parameters => parameters.Add(test => test.Forget, true));

        // Assert
        Assert.Equal("detail", originalView);
        pane.WaitForAssertion(() => Assert.Equal("list", pane.Find(".pane-layout__grid").GetAttribute("data-view")));
        Assert.Single(module.Invocations, invocation => invocation.Identifier == "restoreList");
    }

    [Theory]
    [InlineData(PaneDetailPresentation.Sheet, "default")]
    [InlineData(PaneDetailPresentation.TallSheet, "tall")]
    public async Task NarrowPaneOpensTheDetailAsASheetOverTheList(PaneDetailPresentation presentation, string kind)
    {
        // Arrange
        await using var ui = new BunitContext();
        var module = SetupNarrowDetailSheet(ui);
        var pane = Render(ui, presentation: presentation);

        // Act
        await pane.Find("button[aria-label='Open Second item']").ClickAsync(new());

        // Assert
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
    }

    [Theory]
    [InlineData(PaneDetailPresentation.Sheet)]
    [InlineData(PaneDetailPresentation.TallSheet)]
    public async Task NarrowPaneOpensTheDetailAsASheetOverTheListThatCloseDismisses(PaneDetailPresentation presentation)
    {
        // Arrange
        await using var ui = new BunitContext();
        var module = SetupNarrowDetailSheet(ui);
        var pane = Render(ui, presentation: presentation);
        await pane.Find("button[aria-label='Open Second item']").ClickAsync(new());

        // Act
        await pane.Find(".pane-layout__sheet-close").ClickAsync(new());

        // Assert
        Assert.Single(module.Invocations, invocation => invocation.Identifier == "closeDetailSheet");
        Assert.Equal(1, pane.Instance.Backs);
        Assert.Equal("list", pane.Find(".pane-layout__grid").GetAttribute("data-view"));
    }

    [Fact]
    public async Task OpeningTheDetailSheetClosesAnOpenRailSheetFirst()
    {
        // Arrange
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openRailSheet", _ => true).SetResult(true);
        module.SetupVoid("closeRailSheet", _ => true).SetVoidResult();
        module.Setup<bool>("openDetailSheet", _ => true).SetResult(true);
        module.Setup<bool>("hasSelection", _ => true).SetResult(true);
        var pane = Render(ui, presentation: PaneDetailPresentation.Sheet);
        await pane.Find(".pane-layout__rail-toggle").ClickAsync(new());

        // Act
        // For example, browser Forward selects an item while filters are open.
        await pane.Find("button[aria-label='Open Second item']").ClickAsync(new());

        // Assert
        pane.WaitForAssertion(() => Assert.Single(module.Invocations, invocation => invocation.Identifier == "openDetailSheet"));
        var calls = module.Invocations.Select(invocation => invocation.Identifier).ToList();
        Assert.True(calls.IndexOf("closeRailSheet") is >= 0 and var closed && closed < calls.IndexOf("openDetailSheet"));
        Assert.Equal("false", pane.Find(".pane-layout__rail-toggle").GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task WidePaneKeepsASheetPresentedDetailBesideTheList()
    {
        // Arrange
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openDetailSheet", _ => true).SetResult(false);
        var pane = Render(ui, presentation: PaneDetailPresentation.Sheet);

        // Act
        await pane.Find("button[aria-label='Open Second item']").ClickAsync(new());

        // Assert
        Assert.Equal("list", pane.Find(".pane-layout__grid").GetAttribute("data-view"));
        Assert.Contains("Second item", pane.Find(".pane-layout__detail").TextContent);
        Assert.Single(module.Invocations, invocation => invocation.Identifier == "openDetailSheet");
        Assert.DoesNotContain(module.Invocations, invocation => invocation.Identifier is "hasSelection" or "closeDetailSheet");
    }

    [Fact]
    public async Task EscapeOrATapOutsideTheDetailSheetGoesBack()
    {
        // Arrange
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openDetailSheet", _ => true).SetResult(true);
        module.Setup<bool>("hasSelection", _ => true).SetResult(true);
        var pane = Render(ui, presentation: PaneDetailPresentation.Sheet);
        await pane.Find("button[aria-label='Open Second item']").ClickAsync(new());

        // Act
        await pane.InvokeAsync(() => pane.FindComponent<PaneLayout>().Instance.DetailSheetClosed(dismissed: true));

        // Assert
        Assert.Equal(1, pane.Instance.Backs);
        // The script already hid the sheet and returned focus to the row that opened it.
        Assert.DoesNotContain(module.Invocations, invocation => invocation.Identifier == "closeDetailSheet");
    }

    [Fact]
    public async Task SelectingAgainAfterDismissingTheDetailSheetRaisesItAgain()
    {
        // Arrange
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openDetailSheet", _ => true).SetResult(true);
        module.Setup<bool>("hasSelection", _ => true).SetResult(true);
        var pane = Render(ui, presentation: PaneDetailPresentation.Sheet);
        await pane.Find("button[aria-label='Open Second item']").ClickAsync(new());
        await pane.InvokeAsync(() => pane.FindComponent<PaneLayout>().Instance.DetailSheetClosed(dismissed: true));

        // Act
        await pane.Find("button[aria-label='Open First item']").ClickAsync(new());

        // Assert
        Assert.Equal(2, module.Invocations.Count(invocation => invocation.Identifier == "openDetailSheet"));
    }

    [Fact]
    public async Task WideningThePaneClosesTheDetailSheetButKeepsTheSelection()
    {
        // Arrange
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openDetailSheet", _ => true).SetResult(true);
        module.Setup<bool>("hasSelection", _ => true).SetResult(true);
        var pane = Render(ui, presentation: PaneDetailPresentation.Sheet);
        await pane.Find("button[aria-label='Open Second item']").ClickAsync(new());

        // Act
        await pane.InvokeAsync(() => pane.FindComponent<PaneLayout>().Instance.DetailSheetClosed(dismissed: false));

        // Assert
        Assert.Equal(0, pane.Instance.Backs);
        Assert.Contains("Second item", pane.Find(".pane-layout__detail").TextContent);
    }

    [Fact]
    public async Task ClosingTheDetailFromThePaneClosesItsSheet()
    {
        // Arrange
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openDetailSheet", _ => true).SetResult(true);
        module.SetupVoid("closeDetailSheet", _ => true).SetVoidResult();
        module.Setup<bool>("hasSelection", _ => true).SetResult(true);
        var pane = Render(ui, presentation: PaneDetailPresentation.Sheet);
        await pane.Find("button[aria-label='Open Second item']").ClickAsync(new());

        // Act
        // For example, browser Back removes the selection from the URL.
        pane.Render(parameters => parameters.Add(test => test.Unlink, true));

        // Assert
        pane.WaitForAssertion(() => Assert.Single(module.Invocations, invocation => invocation.Identifier == "closeDetailSheet"));
        Assert.Equal(0, pane.Instance.Backs);
    }

    [Fact]
    public async Task DetailSheetClosesWhenTheSelectedItemGoesAway()
    {
        // Arrange
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openDetailSheet", _ => true).SetResult(true);
        module.SetupVoid("closeDetailSheet", _ => true).SetVoidResult();
        var selection = module.Setup<bool>("hasSelection", _ => true);
        selection.SetResult(true);
        var pane = Render(ui, presentation: PaneDetailPresentation.Sheet);
        await pane.Find("button[aria-label='Open Second item']").ClickAsync(new());

        // Act
        selection.SetResult(false);
        pane.Render(parameters => parameters.Add(test => test.Forget, true));

        // Assert
        pane.WaitForAssertion(() => Assert.Single(module.Invocations, invocation => invocation.Identifier == "closeDetailSheet"));
        Assert.Equal("list", pane.Find(".pane-layout__grid").GetAttribute("data-view"));
    }

    [Fact]
    public async Task DeepLinkToAnItemOpensItsSheet()
    {
        // Arrange
        await using var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openDetailSheet", _ => true).SetResult(true);
        module.Setup<bool>("hasSelection", _ => true).SetResult(true);

        // Act
        var pane = Render(ui, presentation: PaneDetailPresentation.Sheet, link: "Second item");

        // Assert
        pane.WaitForAssertion(() => Assert.Single(module.Invocations, invocation => invocation.Identifier == "openDetailSheet"));
        Assert.Contains("Second item", pane.Find(".pane-layout__detail").TextContent);
    }

    private static BunitJSModuleInterop SetupNarrowDetail(BunitContext ui)
    {
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openDetail", _ => true).SetResult(true);
        module.SetupVoid("focusDetail", _ => true).SetVoidResult();
        module.SetupVoid("restoreList", _ => true).SetVoidResult();
        module.Setup<bool>("hasSelection", _ => true).SetResult(true);
        return module;
    }

    private static BunitJSModuleInterop SetupNarrowRail(BunitContext ui)
    {
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openRailSheet", _ => true).SetResult(true);
        module.SetupVoid("closeRailSheet", _ => true).SetVoidResult();
        return module;
    }

    private static BunitJSModuleInterop SetupNarrowDetailSheet(BunitContext ui)
    {
        var module = ui.JSInterop.SetupModule(Module);
        module.Setup<bool>("openDetailSheet", _ => true).SetResult(true);
        module.SetupVoid("closeDetailSheet", _ => true).SetVoidResult();
        module.Setup<bool>("hasSelection", _ => true).SetResult(true);
        return module;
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
