using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TayOs.Components;
using TayOs.Components.Panes;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class DashboardToastTests
{
    [Fact]
    public async Task StackCombinesDuplicatesAndQueuesOverflowUntilDismissed()
    {
        // Arrange
        await using var stack = new ToastStack();

        // Act
        await stack.ShowAllAsync();

        // Assert
        Assert.Equal(["First", "Second", "Third"], stack.VisibleMessages());
        Assert.Equal(["First", "Third"], stack.View.FindAll("[aria-live=assertive] > span").Select(e => e.TextContent));
        Assert.Equal("Second", stack.View.Find("[aria-live=polite] > span").TextContent);
    }

    [Fact]
    public async Task ErrorAndWarningToastsStayUntilDismissed()
    {
        // Arrange
        await using var stack = new ToastStack();
        await stack.ShowAllAsync();

        // Act
        stack.Time.Advance(TimeSpan.FromMinutes(1));

        // Assert
        Assert.Equal(["First", "Second", "Third"], stack.VisibleMessages());
    }

    [Theory]
    [InlineData("First", "Second,Third,Fourth")]
    [InlineData("First,Second", "Third,Fourth")]
    public async Task DismissingAToastShowsTheNextQueuedMessage(string dismissed, string visible)
    {
        // Arrange
        await using var stack = new ToastStack();
        await stack.ShowAllAsync();
        var messages = dismissed.Split(',');
        foreach (var message in messages[..^1])
        {
            await stack.DismissAsync(message);
        }

        // Act
        await stack.DismissAsync(messages[^1]);

        // Assert
        Assert.Equal(visible.Split(','), stack.VisibleMessages());
    }

    [Fact]
    public async Task DismissingAToastWhileOthersRemainMovesFocusWithoutReportingTheLastDismissal()
    {
        // Arrange
        await using var stack = new ToastStack();
        await stack.ShowAllAsync();
        await stack.DismissAsync("First");
        await stack.DismissAsync("Second");

        // Act
        await stack.DismissAsync("Third");

        // Assert
        Assert.Equal(3, stack.Focus.Invocations.Count);
        Assert.False(stack.LastDismissed);
    }

    [Fact]
    public async Task DismissingTheLastToastReportsIt()
    {
        // Arrange
        await using var stack = new ToastStack();
        await stack.ShowAllAsync();
        foreach (var message in new[] { "First", "Second", "Third" })
        {
            await stack.DismissAsync(message);
        }

        // Act
        await stack.DismissAsync("Fourth");

        // Assert
        Assert.True(stack.LastDismissed);
    }

    [Theory]
    [InlineData(NotificationSeverity.Info)]
    [InlineData(NotificationSeverity.Success)]
    public async Task AnInfoOrSuccessToastIsAnnouncedPolitely(NotificationSeverity severity)
    {
        // Arrange
        await using var stack = new ToastStack();

        // Act
        await stack.Notifications.ShowAsync(new("Saved", severity));

        // Assert
        Assert.Equal("Saved", stack.View.Find("[aria-live=polite] > span").TextContent);
    }

    [Theory]
    [InlineData(NotificationSeverity.Info)]
    [InlineData(NotificationSeverity.Success)]
    public async Task AutoDismissPausesWhileTheToastKeepsFocusAfterTheMouseLeaves(NotificationSeverity severity)
    {
        // Arrange
        await using var stack = new ToastStack();
        await stack.Notifications.ShowAsync(new("Saved", severity));
        stack.Time.Advance(TimeSpan.FromSeconds(2));
        var toast = stack.View.Find(".toast");
        await toast.TriggerEventAsync("onmouseenter", new MouseEventArgs());
        await toast.TriggerEventAsync("onfocusin", new FocusEventArgs());
        await toast.TriggerEventAsync("onmouseleave", new MouseEventArgs());

        // Act
        stack.Time.Advance(TimeSpan.FromMinutes(1));

        // Assert
        Assert.Single(stack.View.FindAll(".toast"));
    }

    [Theory]
    [InlineData(NotificationSeverity.Info, 2999, 1)]
    [InlineData(NotificationSeverity.Info, 3000, 0)]
    [InlineData(NotificationSeverity.Success, 2999, 1)]
    [InlineData(NotificationSeverity.Success, 3000, 0)]
    public async Task AutoDismissUsesRemainingTimeAndPausesDuringHoverOrFocus(NotificationSeverity severity, int elapsedMilliseconds,
        int remaining)
    {
        // Arrange
        await using var stack = new ToastStack();
        await stack.Notifications.ShowAsync(new("Saved", severity));
        stack.Time.Advance(TimeSpan.FromSeconds(2));
        var toast = stack.View.Find(".toast");
        await toast.TriggerEventAsync("onmouseenter", new MouseEventArgs());
        await toast.TriggerEventAsync("onfocusin", new FocusEventArgs());
        await toast.TriggerEventAsync("onmouseleave", new MouseEventArgs());
        stack.Time.Advance(TimeSpan.FromMinutes(1));
        await toast.TriggerEventAsync("onfocusout", new FocusEventArgs());

        // Act
        stack.Time.Advance(TimeSpan.FromMilliseconds(elapsedMilliseconds));

        // Assert
        stack.View.WaitForAssertion(() => Assert.Equal(remaining, stack.View.FindAll(".toast").Count));
    }

    /// <summary>The toast stack with a fake clock, listening for its last dismissal.</summary>
    private sealed class ToastStack : IAsyncDisposable
    {
        private readonly BunitContext _ui = new();

        public ToastStack()
        {
            Focus = _ui.JSInterop.SetupVoid("Blazor._internal.domWrapper.focus", _ => true).SetVoidResult();
            _ui.Services.AddSingleton<TimeProvider>(Time).AddSingleton(Notifications);
            View = _ui.Render<DashboardToasts>(p => p.Add(c => c.OnLastDismissed, () => LastDismissed = true));
        }

        public FakeTimeProvider Time { get; } = new();

        public PaneNotifications Notifications { get; } = new();

        public JSRuntimeInvocationHandler Focus { get; }

        public IRenderedComponent<DashboardToasts> View { get; }

        public bool LastDismissed { get; private set; }

        /// <summary>Shows three errors, a warning and two duplicates, so Fourth waits in the queue.</summary>
        public async Task ShowAllAsync()
        {
            foreach (var message in new[] { "First", "Second", "First", "Third", "Fourth", "Fourth" })
            {
                await Notifications.ShowAsync(new(message, message == "Second" ? NotificationSeverity.Warning : NotificationSeverity.Error));
            }
        }

        public Task DismissAsync(string message) =>
            View.Find($"button[aria-label='Dismiss notification: {message}']").ClickAsync(new());

        public string[] VisibleMessages() => View.FindAll(".toast > span").Select(e => e.TextContent).ToArray();

        public ValueTask DisposeAsync() => _ui.DisposeAsync();
    }
}
