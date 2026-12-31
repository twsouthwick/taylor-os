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

    // A connection's change also reaches a watch on every connection of that topic, and the pane re-renders.
    public static TheoryData<bool, ChangeTopic, int> Publications => new()
    {
        { false, CalendarChangeTopics.Calendar(), 0 },
        { true, MailChangeTopics.Inbox(), 0 },
        { true, ChangeTopic.Jobs, 0 },
        { true, CalendarChangeTopics.Calendar("work"), 1 },
        { true, ChangeTopic.Account("work"), 1 },
    };

    [Theory]
    [MemberData(nameof(Publications))]
    public async Task ReloadsOnlyForTheWatchedTopicsOfTheContextsOwner(bool sameOwner, ChangeTopic topic, int reloads)
    {
        // Arrange
        var changes = new FakeOwnerChanges(Owner);
        await using var context = CreateContext(changes);
        var pane = Render(context, Owner, [CalendarChangeTopics.Calendar(), ChangeTopic.Account()]);

        // Act
        await Publish(pane, changes, sameOwner ? Owner : Guid.NewGuid(), topic);

        // Assert
        Assert.Equal(reloads, pane.Instance.Reloads);
        Assert.Equal(reloads.ToString(), pane.Find("output").TextContent);
    }

    [Fact]
    public async Task ChangesDuringAReloadRunOneMoreReload()
    {
        // Arrange
        var changes = new FakeOwnerChanges(Owner);
        await using var context = CreateContext(changes);
        var pane = Render(context, Owner, [ChangeTopic.News]);
        var first = new TaskCompletionSource();
        pane.Instance.Next = first.Task;
        await Publish(pane, changes, Owner, ChangeTopic.News);
        pane.Instance.Next = null;
        await Publish(pane, changes, Owner, ChangeTopic.News);
        await Publish(pane, changes, Owner, ChangeTopic.News);
        var reloadsWhileBusy = pane.Instance.Reloads;

        // Act
        await pane.InvokeAsync(first.SetResult);

        // Assert
        Assert.Equal(1, reloadsWhileBusy);
        pane.WaitForAssertion(() => Assert.Equal(2, pane.Instance.Reloads));
    }

    [Fact]
    public async Task AReloadFailureReachesTheErrorBoundary()
    {
        // Arrange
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

        // Act
        await boundary.InvokeAsync(() => changes.Publish(Owner, ChangeTopic.News));

        // Assert
        boundary.WaitForAssertion(() => Assert.Equal("Failed: Unexpected.", boundary.Markup));
    }

    [Fact]
    public async Task DisposingThePaneStopsWatching()
    {
        // Arrange
        var changes = new FakeOwnerChanges(Owner);
        await using var context = CreateContext(changes);
        var instance = Render(context, Owner, [MailChangeTopics.Inbox(), ChangeTopic.Account()]).Instance;
        var watching = changes.ActiveCallbacks;

        // Act
        await context.DisposeComponentsAsync();

        // Assert
        Assert.Equal(2, watching);
        Assert.True(instance.Disposed);
        Assert.Equal(0, changes.ActiveCallbacks);
    }

    [Fact]
    public async Task AChangeAfterDisposalDoesNotReloadThePane()
    {
        // Arrange
        var changes = new FakeOwnerChanges(Owner);
        await using var context = CreateContext(changes);
        var instance = Render(context, Owner, [MailChangeTopics.Inbox(), ChangeTopic.Account()]).Instance;
        await context.DisposeComponentsAsync();

        // Act
        changes.Publish(Owner, MailChangeTopics.Inbox());

        // Assert
        Assert.Equal(0, instance.Reloads);
    }

    [Fact]
    public async Task WithoutAnOwnerNothingIsWatched()
    {
        // Arrange
        var changes = new FakeOwnerChanges(Owner);
        await using var context = CreateContext(changes);

        // Act
        Render(context, null, [ChangeTopic.Jobs]);

        // Assert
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
