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
        await using var ui = new BunitContext();
        var time = new FakeTimeProvider();
        var notifications = new PaneNotifications();
        var focus = ui.JSInterop.SetupVoid("Blazor._internal.domWrapper.focus", _ => true).SetVoidResult();
        ui.Services.AddSingleton<TimeProvider>(time).AddSingleton(notifications);
        var lastDismissed = false;
        var view = ui.Render<DashboardToasts>(p => p.Add(c => c.OnLastDismissed, () => lastDismissed = true));

        foreach (var message in new[] { "First", "Second", "First", "Third", "Fourth", "Fourth" })
        {
            await notifications.ShowAsync(new(message, message == "Second" ? NotificationSeverity.Warning : NotificationSeverity.Error));
        }

        Assert.Equal(["First", "Second", "Third"], VisibleMessages());
        Assert.Equal(["First", "Third"], view.FindAll("[aria-live=assertive] > span").Select(e => e.TextContent));
        Assert.Equal("Second", view.Find("[aria-live=polite] > span").TextContent);
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(["First", "Second", "Third"], VisibleMessages());

        await view.Find("button[aria-label='Dismiss notification: First']").ClickAsync(new());
        Assert.Equal(["Second", "Third", "Fourth"], VisibleMessages());
        await view.Find("button[aria-label='Dismiss notification: Second']").ClickAsync(new());
        Assert.Equal(["Third", "Fourth"], VisibleMessages());

        await view.Find("button[aria-label='Dismiss notification: Third']").ClickAsync(new());
        Assert.Equal(3, focus.Invocations.Count);
        Assert.False(lastDismissed);
        await view.Find("button[aria-label='Dismiss notification: Fourth']").ClickAsync(new());
        Assert.True(lastDismissed);

        string[] VisibleMessages() => view.FindAll(".toast > span").Select(e => e.TextContent).ToArray();
    }

    [Theory]
    [InlineData(NotificationSeverity.Info)]
    [InlineData(NotificationSeverity.Success)]
    public async Task AutoDismissUsesRemainingTimeAndPausesDuringHoverOrFocus(NotificationSeverity severity)
    {
        await using var ui = new BunitContext();
        var time = new FakeTimeProvider();
        var notifications = new PaneNotifications();
        ui.Services.AddSingleton<TimeProvider>(time).AddSingleton(notifications);
        var view = ui.Render<DashboardToasts>();
        await notifications.ShowAsync(new("Saved", severity));
        Assert.Equal("Saved", view.Find("[aria-live=polite] > span").TextContent);

        time.Advance(TimeSpan.FromSeconds(2));
        var toast = view.Find(".toast");
        await toast.TriggerEventAsync("onmouseenter", new MouseEventArgs());
        await toast.TriggerEventAsync("onfocusin", new FocusEventArgs());
        await toast.TriggerEventAsync("onmouseleave", new MouseEventArgs());
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Single(view.FindAll(".toast"));

        await toast.TriggerEventAsync("onfocusout", new FocusEventArgs());
        time.Advance(TimeSpan.FromMilliseconds(2999));
        Assert.Single(view.FindAll(".toast"));
        time.Advance(TimeSpan.FromMilliseconds(1));
        view.WaitForAssertion(() => Assert.Empty(view.FindAll(".toast")));
    }
}
