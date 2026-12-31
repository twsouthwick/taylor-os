using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Layout;
using TayOs.Models;
using TayOs.Pages;
using Xunit;

namespace TayOs.Panes.Tests;

[Trait("Category", "Unit")]
public sealed class PaneCompositionTests
{
    [Fact]
    public async Task PageLayoutAppliesTheCatalogStyleWhileKeepingTheSameBlocksInReadingOrder()
    {
        // Arrange
        await using var ui = new BunitContext();
        var layout = new PageLayout([new PageRow([new PageColumn(["first"]), new PageColumn(["second"])])]);
        var blocks = new Dictionary<string, PaneControl>
        {
            ["first"] = new PaneTextControl("first", PaneRegion.Main, "First block"),
            ["second"] = new PaneTextControl("second", PaneRegion.Main, "Second block"),
        };
        var content = new PageLayoutControl.Content(layout, blocks) { Style = PageLayoutStyles.Find("focus") };

        // Act
        var rendered = ui.Render<PaneControlShell>(p => p.Add(x => x.Title, "Example")
            .Add(x => x.Context, new PaneViewContext([], null, default, default))
            .Add(x => x.Controls, [PaneControl.For<PageLayoutControl, PageLayoutControl.Content>("layout", PaneRegion.Main, content)]));

        // Assert
        var page = rendered.Find(".page-layout.page-style-focus");
        Assert.Equal(["First block", "Second block"],
            page.QuerySelectorAll(".page-layout__column").Select(column => column.TextContent.Trim()));
        Assert.False(page.HasAttribute("style"));
    }

    [Fact]
    public void RegistrationIsOrderedIdempotentAndScoped()
    {
        // Arrange
        var services = new ServiceCollection()
            .AddSingleton(new PaneInput("Cancel"))
            .AddPaneView<SecondPane>()
            .AddPaneView<FirstPane>()
            .AddPaneView<SecondPane>();
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var firstScope = provider.CreateScope();
        using var secondScope = provider.CreateScope();
        var firstManager = firstScope.ServiceProvider.GetRequiredService<PaneViewManager>();

        // Act
        var tabs = firstManager.Compose(new([], null, default, default));

        // Assert
        Assert.Equal(
            [("second", "Second", "2"), ("first", "First", "1")],
            tabs.Select(tab => (tab.Id, tab.Title, tab.Icon)).ToArray());
        Assert.NotSame(firstManager, secondScope.ServiceProvider.GetRequiredService<PaneViewManager>());
        Assert.Single(firstScope.ServiceProvider.GetServices<PaneInput>());
    }

    [Fact]
    public async Task ComposedControlsUseTheRegisteredInputAndInvokeTheSuppliedJobCallback()
    {
        // Arrange
        await using var ui = new BunitContext();
        ui.Services.AddSingleton(new PaneInput("Cancel")).AddPaneView<FirstPane>();
        var job = new WorkItemProgress("sample", "test", "Synthetic job", WorkItemStatus.Running, 25, "",
            DateTimeOffset.UnixEpoch, [], []);
        WorkItemProgress? selected = null;
        var context = new PaneViewContext([job], null,
            EventCallback.Factory.Create<WorkItemProgress>(this, item => selected = item), default);

        var page = ui.Services.GetRequiredService<PaneViewManager>().Compose(context).Single().ControlPage;
        var rendered = ui.Render(page.Content(page.Context));

        // Act
        await rendered.Find("button").ClickAsync(new MouseEventArgs());

        // Assert
        Assert.Equal("First", rendered.Find("h2").TextContent.Trim());
        Assert.Equal("Cancel Synthetic job", rendered.Find("button").TextContent);
        Assert.Same(job, selected);
    }

    [Fact]
    public async Task TypedActionsRankCommandsAndKeepRefreshAndRemovalWithTheirSubjects()
    {
        // Arrange
        await using var ui = new BunitContext();
        var clicked = new List<string>();
        PaneButton Action(string text, PaneActionKind kind = PaneActionKind.Secondary) =>
            new(text, EventCallback.Factory.Create(this, () => clicked.Add(text))) { Kind = kind };

        var rendered = ui.Render<PaneControlShell>(p => p.Add(x => x.Title, "Example")
            .Add(x => x.Context, new PaneViewContext([], null, default, default))
            .Add(x => x.Controls,
            [
                new PaneButtonControl("settings", PaneRegion.CommandActions, Action("Settings")),
                new PaneButtonControl("start", PaneRegion.CommandActions, Action("Start", PaneActionKind.Primary)),
                new PaneListControl("sources", PaneRegion.Main, "Sources", "sources-heading",
                [
                    new("a", "Synthetic source", Actions:
                        [Action("Review removal", PaneActionKind.Destructive), Action("Open source", PaneActionKind.Primary)]),
                ])
                {
                    HeaderActions = [Action("Refresh sources", PaneActionKind.Refresh) with { Busy = true }],
                },
            ]));
        var remove = rendered.Find("[aria-label='Destructive actions for Synthetic source'] button");

        // Act
        await remove.ClickAsync(new());

        // Assert
        Assert.Equal(["Start", "Settings"], rendered.FindAll(".pane-command-bar__actions button").Select(button => button.TextContent));
        var refresh = rendered.Find("[aria-labelledby=sources-heading] .pane-card__header button[data-action=refresh]");
        Assert.Equal("true", refresh.GetAttribute("aria-busy"));
        Assert.True(refresh.HasAttribute("disabled"));
        var row = rendered.Find(".control-list li");
        Assert.Equal(["Open source", "Review removal"], row.QuerySelectorAll("button").Select(button => button.TextContent));
        Assert.Equal(["Review removal"], clicked);
    }

    public sealed class FirstPane : ControlPaneView<FakePane>, IPaneView
    {
        public override string Id => "first";
        public override string Title => "First";
        public override string Icon => "1";
    }

    public sealed class SecondPane : ControlPaneView<FakePane>, IPaneView
    {
        public override string Id => "second";
        public override string Title => "Second";
        public override string Icon => "2";
    }

    public sealed record PaneInput(string Label);

    public sealed class FakePane : ControlPane
    {
        [Inject] public PaneInput Input { get; set; } = default!;

        protected override IEnumerable<PaneControl> DescribeControls()
        {
            var job = Assert.Single(Context.WorkItems);
            yield return new PaneButtonControl("cancel", PaneRegion.Main, new($"{Input.Label} {job.Title}", Bind(job, Context.Cancel.InvokeAsync)));
        }
    }
}
