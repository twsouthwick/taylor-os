using Bunit;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Today;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Today.Tests;

[Trait("Category", "Unit")]
public sealed class TodayComponentTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 9, 8, 0, 0, TimeSpan.Zero);
    private static readonly TodayTime Utc = new(TimeZoneInfo.Utc);
    private static readonly PaneInboxMailbox Gmail = new("gmail-1", "Alice Gmail", "Gmail", Now.AddMinutes(-5), null, false, false);

    [Fact]
    public async Task AgendaExpandsTodayAndTomorrowAndFoldsTheRestOfTheWeek()
    {
        await using var ui = new BunitContext();
        var standup = Event("Standup", 10, 11);
        var agenda = CalendarAgenda.Create([new CalendarSnapshot(Now.AddDays(-1), Now.AddDays(8),
            [new OutlookCalendar("work", "Work", [standup, Event("Design", 10.5, 11.5)])])], Now, TimeZoneInfo.Utc);

        var card = ui.Render<TodayAgenda>(parameters => parameters.Add(a => a.Agenda, agenda).Add(a => a.Time, Utc));

        Assert.Equal("Agenda", card.Find("h3").TextContent.Trim());
        Assert.Equal(2, card.FindAll(".today-agenda > .agenda-day, section > .agenda-day").Count);
        Assert.Equal($"Next {agenda.Days.Length - 2} days", card.Find("details.today-agenda__later summary").TextContent);
        Assert.Equal(agenda.Days.Length - 2, card.FindAll("details .agenda-day").Count);
        Assert.Contains("Standup overlaps Design", card.Find(".today-agenda__conflicts").TextContent);
    }

    [Fact]
    public async Task AgendaShowsItsPlaceholderWithoutAnAgenda()
    {
        await using var ui = new BunitContext();

        var card = ui.Render<TodayAgenda>(parameters => parameters.Add(a => a.Placeholder, "Refreshing…").Add(a => a.Time, Utc));

        Assert.Equal("Refreshing…", card.Find("[data-state=no-agenda]").TextContent);
        Assert.Empty(card.FindAll(".agenda-day"));
    }

    [Fact]
    public async Task AgendaDayFlagsConflictsDeclinesAndFreeTime()
    {
        await using var ui = new BunitContext();
        var standup = Event("Standup", 10, 11);
        var declined = Event("Lunch", 12, 13) with { Response = "declined" };
        var day = new AgendaDay(DateOnly.FromDateTime(Now.UtcDateTime), [standup, declined],
            [new CalendarSlot(Now.AddHours(5), Now.AddHours(9))]);

        var view = ui.Render<AgendaDayView>(parameters => parameters
            .Add(d => d.Day, day).Add(d => d.Label, "Today").Add(d => d.Time, Utc)
            .Add(d => d.Conflicted, new HashSet<CalendarEvent> { standup }).Add(d => d.ShowFreeTime, true));

        Assert.StartsWith("Today: ", view.Find("h4").TextContent);
        var events = view.FindAll(".agenda-event");
        Assert.Equal("Overlap", events[0].QuerySelector(".status-chip")?.TextContent);
        Assert.Equal("true", events[1].GetAttribute("data-declined"));
        Assert.Equal("Declined", events[1].QuerySelector(".status-chip")?.TextContent);
        Assert.StartsWith("Free: ", view.Find(".agenda-day__free").TextContent);

        view.Render(parameters => parameters.Add(d => d.Day, day with { Events = [] }).Add(d => d.ShowFreeTime, false));
        Assert.Equal("No saved events.", view.Find(".agenda-day__empty").TextContent);
        Assert.Empty(view.FindAll(".agenda-day__free"));
    }

    [Fact]
    public async Task NeedsYouCountsMessagesAndReportsMarkHandled()
    {
        await using var ui = new BunitContext();
        PaneInboxMessage? handled = null;
        var message = new PaneInboxMessage(Gmail.Alias, "a", "sender@example.test", "", Now, false, null, null, "Reply");

        var card = ui.Render<TodayNeedsYou>(parameters => parameters
            .Add(c => c.Inbox, new PaneInboxToday([Gmail with { LastError = "Sync failed." }], new(PaneInboxGroup.NeedsYou, 3, [message])))
            .Add(c => c.Time, Utc).Add(c => c.OnMarkHandled, value => handled = value));

        Assert.Equal("3", card.Find(".today-card__count").TextContent);
        Assert.Equal("(No subject)", card.Find(".today-message strong").TextContent);
        Assert.Equal("Showing 1 of 3. See the rest in Mail.", card.Find(".today-card__more").TextContent);
        Assert.Contains("See Sources", card.Find(".today-card__warning").TextContent);
        await card.InvokeAsync(() => card.Find("button").Click());
        Assert.Same(message, handled);
    }

    [Fact]
    public async Task ActiveJobsListOnlyUnfinishedJobs()
    {
        await using var ui = new BunitContext();

        var card = ui.Render<TodayActiveJobs>(parameters => parameters.Add(c => c.Jobs,
            [Job("a", WorkItemStatus.Running), Job("b", WorkItemStatus.Completed)]));

        Assert.Equal("a — Running: Running", Assert.Single(card.FindAll("li")).TextContent);
        Assert.Equal("1", card.Find(".today-card__count").TextContent);
        card.Render(parameters => parameters.Add(c => c.Jobs, []));
        Assert.Equal("No active jobs.", card.Find(".today-card__empty").TextContent);
        Assert.Empty(card.FindAll(".today-card__count"));
    }

    [Fact]
    public async Task CalendarSourceDisablesRefreshWhileRunningAndReportsInclusionChanges()
    {
        await using var ui = new BunitContext();
        (string Calendar, bool Included)? change = null;
        var account = new CalendarAccount("outlook-1", "Alice Outlook", new CalendarSnapshot(Now, Now.AddDays(7),
            [new OutlookCalendar("work", "Work", [])]), ["work"], Now);

        var source = ui.Render<CalendarSource>(parameters => parameters
            .Add(s => s.Account, account).Add(s => s.Time, Utc).Add(s => s.Job, Job("cal", WorkItemStatus.Running))
            .Add(s => s.OnIncludeChanged, value => change = value));

        Assert.Equal("Alice Outlook", source.Find("legend").TextContent);
        Assert.True(source.Find("button").HasAttribute("disabled"));
        var include = source.Find("label.calendar-inclusion input");
        Assert.False(include.HasAttribute("checked"));
        await source.InvokeAsync(() => include.Change(true));
        Assert.Equal(("work", true), change);
    }

    [Fact]
    public async Task InboxSourceShowsTheLastErrorAndActiveRefresh()
    {
        await using var ui = new BunitContext();

        var source = ui.Render<InboxSource>(parameters => parameters
            .Add(s => s.Mailbox, Gmail with { LastError = "Sync failed." }).Add(s => s.Time, Utc).Add(s => s.Active, true));

        Assert.Equal("Alice Gmail (Gmail)", source.Find("legend").TextContent);
        Assert.Contains("Sync failed. Showing the last successful sync.", source.Markup);
        Assert.Equal("Refreshing Inbox…", source.Find("button").TextContent);
        Assert.True(source.Find("button").HasAttribute("disabled"));
    }

    private static CalendarEvent Event(string title, double start, double end) =>
        new(title, null, title, Now.AddHours(start - 8), Now.AddHours(end - 8), null, null, "busy", "accepted", false);

    private static WorkItemProgress Job(string id, WorkItemStatus status) =>
        new(id, "Today", id, status, 0, status.ToString(), Now, [], [], JobKind.SyncCalendar, "outlook-1");
}
