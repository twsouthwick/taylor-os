using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests;

[Trait("Category", "Unit")]
public sealed class PaneWatchTests
{
    private static readonly Guid Owner = Guid.NewGuid();

    [Fact]
    public async Task ReloadsOnlyForTheWatchedTopicsOfTheContextsOwner()
    {
        var changes = new FakeOwnerChanges(Owner);
        await using var context = CreateContext(changes);
        var pane = Render(context, Owner, [CalendarChangeTopics.Calendar(), ChangeTopic.Account()]);

        await Publish(pane, changes, Guid.NewGuid(), CalendarChangeTopics.Calendar());
        await Publish(pane, changes, Owner, MailChangeTopics.Inbox());
        await Publish(pane, changes, Owner, ChangeTopic.Jobs);
        Assert.Equal(0, pane.Instance.Reloads);

        // A connection's change also reaches a watch on every connection of that topic, and the pane re-renders.
        await Publish(pane, changes, Owner, CalendarChangeTopics.Calendar("work"));
        Assert.Equal(1, pane.Instance.Reloads);
        Assert.Equal("1", pane.Find("output").TextContent);
        await Publish(pane, changes, Owner, ChangeTopic.Account("work"));
        Assert.Equal(2, pane.Instance.Reloads);
    }

    [Fact]
    public async Task ChangesDuringAReloadRunOneMoreReload()
    {
        var changes = new FakeOwnerChanges(Owner);
        await using var context = CreateContext(changes);
        var pane = Render(context, Owner, [ChangeTopic.News]);
        var first = new TaskCompletionSource();
        pane.Instance.Next = first.Task;

        await Publish(pane, changes, Owner, ChangeTopic.News);
        pane.Instance.Next = null;
        await Publish(pane, changes, Owner, ChangeTopic.News);
        await Publish(pane, changes, Owner, ChangeTopic.News);
        Assert.Equal(1, pane.Instance.Reloads);

        await pane.InvokeAsync(first.SetResult);
        pane.WaitForAssertion(() => Assert.Equal(2, pane.Instance.Reloads));
    }

    [Fact]
    public async Task AReloadFailureReachesTheErrorBoundary()
    {
        var changes = new FakeOwnerChanges(Owner);
        await using var context = CreateContext(changes);
        var boundary = context.Render<ErrorBoundary>(parameters => parameters
            .Add(b => b.ChildContent, builder =>
            {
                builder.OpenComponent<CascadingValue<ITayOsUser>>(0);
                builder.AddComponentParameter(1, nameof(CascadingValue<ITayOsUser>.Value), new TestCurrentUser(Owner, changes));
                builder.AddComponentParameter(2, nameof(CascadingValue<ITayOsUser>.ChildContent), (RenderFragment)(pane =>
                {
                    pane.OpenComponent<WatchingPane>(0);
                    pane.AddComponentParameter(1, nameof(WatchingPane.Context), Context(Owner));
                    pane.AddComponentParameter(2, nameof(WatchingPane.Topics), new[] { ChangeTopic.News });
                    pane.AddComponentParameter(3, nameof(WatchingPane.Failure), new InvalidOperationException("Unexpected."));
                    pane.CloseComponent();
                }));
                builder.CloseComponent();
            })
            .Add(b => b.ErrorContent, error => builder => builder.AddContent(0, $"Failed: {error.Message}")));

        await boundary.InvokeAsync(() => changes.Publish(Owner, ChangeTopic.News));

        boundary.WaitForAssertion(() => Assert.Equal("Failed: Unexpected.", boundary.Markup));
    }

    [Fact]
    public async Task DisposingThePaneStopsWatching()
    {
        var changes = new FakeOwnerChanges(Owner);
        await using var context = CreateContext(changes);
        var pane = Render(context, Owner, [MailChangeTopics.Inbox(), ChangeTopic.Account()]);
        var instance = pane.Instance;
        Assert.Equal(2, changes.ActiveCallbacks);

        await context.DisposeComponentsAsync();

        Assert.True(instance.Disposed);
        Assert.Equal(0, changes.ActiveCallbacks);
        changes.Publish(Owner, MailChangeTopics.Inbox());
        Assert.Equal(0, instance.Reloads);
    }

    [Fact]
    public async Task WithoutAnOwnerNothingIsWatched()
    {
        var changes = new FakeOwnerChanges(Owner);
        await using var context = CreateContext(changes);

        Render(context, null, [ChangeTopic.Jobs]);

        Assert.Empty(changes.Watches);
    }

    // Panes watch through the cascaded user's change feature, so nothing is registered in DI.
    private static BunitContext CreateContext(FakeOwnerChanges changes)
    {
        var context = new BunitContext();
        context.Services.AddSingleton(changes);
        return context;
    }

    private static IRenderedComponent<WatchingPane> Render(BunitContext context, Guid? owner, ChangeTopic[] topics) =>
        context.Render<WatchingPane>(parameters =>
        {
            parameters.Add(p => p.Context, Context(owner)).Add(p => p.Topics, topics);
            if (owner is { } id)
                parameters.Add(p => p.User, new TestCurrentUser(id, context.Services.GetRequiredService<FakeOwnerChanges>()));
        });

    private static PaneViewContext Context(Guid? owner) => new([], null, default, default, OwnerId: owner);

    private static Task Publish(IRenderedComponent<WatchingPane> pane, FakeOwnerChanges changes, Guid owner, ChangeTopic topic) =>
        pane.InvokeAsync(() => changes.Publish(owner, topic));

    private sealed class WatchingPane : PaneComponent
    {
        [Parameter] public ChangeTopic[] Topics { get; set; } = [];
        [Parameter] public Exception? Failure { get; set; }

        public int Reloads { get; private set; }
        public Task? Next { get; set; }
        public bool Disposed { get; private set; }

        protected override void OnInitialized() => Watch(Topics, ReloadAsync);

        private async Task ReloadAsync()
        {
            Reloads++;
            if (Failure is not null)
            {
                throw Failure;
            }
            if (Next is { } next)
            {
                await next;
            }
        }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "output");
            builder.AddContent(1, Reloads);
            builder.CloseElement();
        }

        protected override void Dispose(bool disposing) => Disposed = true;
    }
}
