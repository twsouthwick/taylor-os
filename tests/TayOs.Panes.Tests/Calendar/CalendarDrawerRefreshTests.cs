using Bunit;
using Microsoft.AspNetCore.Components;
using TayOs.Components.Panes.Calendar;
using Xunit;

namespace TayOs.Panes.Tests.Calendar;

[Trait("Category", "Unit")]
public sealed class CalendarDrawerRefreshTests
{
    [Fact]
    public async Task RefreshIsAnIconNextToTheTitleWithoutAChooseCalendarsShortcut()
    {
        await using var ui = new BunitContext();
        var refreshes = 0;
        var drawer = ui.Render<CalendarDrawer>(parameters => parameters.Add(d => d.Model, Model("Last synced 2 h ago.", null, false,
            EventCallback.Factory.Create(this, () => refreshes++))));

        var refresh = drawer.Find(".drawer__title .pane-refresh");
        Assert.Equal("Calendars", drawer.Find(".drawer__title h3").TextContent);
        Assert.Equal("Refresh calendars", refresh.GetAttribute("aria-label"));
        Assert.Equal("Refresh calendars. Last synced 2 h ago.", refresh.GetAttribute("title"));
        Assert.Contains("Last synced 2 h ago.", drawer.Find(".sync").TextContent);
        Assert.DoesNotContain("Choose calendars", drawer.Markup);
        await refresh.ClickAsync(new());
        Assert.Equal(1, refreshes);
    }

    [Fact]
    public async Task RunningRefreshSpinsAndIsDisabled()
    {
        await using var ui = new BunitContext();

        var drawer = ui.Render<CalendarDrawer>(parameters => parameters.Add(d => d.Model,
            Model("Last synced 2 h ago.", "Refreshing 1 calendar account…", true, default)));

        var refresh = drawer.Find(".pane-refresh");
        Assert.Equal("true", refresh.GetAttribute("aria-busy"));
        Assert.True(refresh.HasAttribute("disabled"));
        Assert.Equal("Refreshing 1 calendar account…", refresh.GetAttribute("title"));
        Assert.Equal("Refreshing 1 calendar account…", drawer.Find("[role=status]").TextContent);
    }

    [Fact]
    public async Task NoRefreshWithoutCalendarSources()
    {
        await using var ui = new BunitContext();

        var drawer = ui.Render<CalendarDrawer>(parameters => parameters.Add(d => d.Model, Model(null, null, true, default)));

        Assert.Empty(drawer.FindAll("button"));
    }

    private static CalendarDrawerData Model(string? synced, string? refreshing, bool disabled, EventCallback refresh) =>
        new([], synced, refreshing, disabled, refresh, default, [], [], default, true, null);
}
