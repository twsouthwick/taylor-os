using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Layout;
using TayOs.Models;
using Xunit;

namespace TayOs.Panes.Tests;

[Trait("Category", "Unit")]
public sealed class PaneCompositionTests
{
    [Fact]
    public void RegistrationIsOrderedIdempotentAndScoped()
    {
        var services = new ServiceCollection()
            .AddPaneView<SecondPane>()
            .AddPaneView<FirstPane>()
            .AddPaneView<SecondPane>();
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var firstScope = provider.CreateScope();
        using var secondScope = provider.CreateScope();
        var firstManager = firstScope.ServiceProvider.GetRequiredService<PaneViewManager>();
        var tabs = firstManager.Compose(new([], null, default, default));

        Assert.Equal(
            [("second", "Second", "2"), ("first", "First", "1")],
            tabs.Select(tab => (tab.Id, tab.Title, tab.Icon)).ToArray());
        Assert.NotSame(firstManager, secondScope.ServiceProvider.GetRequiredService<PaneViewManager>());
        Assert.Single(firstScope.ServiceProvider.GetServices<PaneInput>());
    }

    [Fact]
    public async Task ComposedControlsUseTheRegisteredInputAndInvokeTheSuppliedJobCallback()
    {
        await using var ui = new BunitContext();
        ui.Services.AddPaneView<FirstPane>();
        var job = new WorkItemProgress("sample", "test", "Synthetic job", WorkItemStatus.Running, 25, "",
            DateTimeOffset.UnixEpoch, [], []);
        WorkItemProgress? selected = null;
        var context = new PaneViewContext([job], null,
            EventCallback.Factory.Create<WorkItemProgress>(this, item => selected = item), default);

        var tab = Assert.Single(ui.Services.GetRequiredService<PaneViewManager>().Compose(context));
        var page = tab.ControlPage;
        var rendered = ui.Render<DynamicComponent>(parameters => parameters
            .Add(component => component.Type, page.ControllerType)
            .Add(component => component.Parameters, new Dictionary<string, object>
            {
                [nameof(ControlPane.Title)] = tab.Title,
                [nameof(ControlPane.Context)] = page.Context
            }));
        Assert.Equal("Cancel Synthetic job", rendered.Find("button").TextContent);
        await rendered.Find("button").ClickAsync(new MouseEventArgs());
        Assert.Same(job, selected);
    }

    [Fact]
    public async Task TypedActionsRankCommandsAndKeepRefreshAndRemovalWithTheirSubjects()
    {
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

        Assert.Equal(["Start", "Settings"], rendered.FindAll(".pane-command-bar__actions button").Select(button => button.TextContent));
        var refresh = rendered.Find("[aria-labelledby=sources-heading] .pane-card__header button[data-action=refresh]");
        Assert.Equal("true", refresh.GetAttribute("aria-busy"));
        Assert.True(refresh.HasAttribute("disabled"));
        var row = rendered.Find(".control-list li");
        Assert.Equal(["Open source", "Review removal"], row.QuerySelectorAll("button").Select(button => button.TextContent));
        var remove = rendered.Find("[aria-label='Destructive actions for Synthetic source'] button");
        await remove.ClickAsync(new());
        Assert.Equal(["Review removal"], clicked);
    }

    public sealed class FirstPane : ControlPaneView<FakePane>, IPaneView
    {
        public override string Id => "first";
        public override string Title => "First";
        public override string Icon => "1";
        public static void RegisterServices(IServiceCollection services) => services.TryAddSingleton(new PaneInput("Cancel"));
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
