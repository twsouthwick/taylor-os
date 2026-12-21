using Bunit;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Today;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Today;

[Trait("Category", "Unit")]
public sealed class TodayComponentTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 9, 8, 0, 0, TimeSpan.Zero);
    private static readonly TodayTime Utc = new(TimeZoneInfo.Utc);
    private static readonly PaneInboxMailbox Gmail = new("gmail-1", "Alice Gmail", "Gmail", Now.AddMinutes(-5), null, false, false);

    [Fact]
    public async Task WeekMarksBusyTimeAndConflictsAndExpandsOnlySelectedDay()
    {
        await using var ui = new BunitContext();
        PaneCardTests.SetupPreferences(ui);
        var standup = Event("Standup", 10, 11);
        var tomorrow = Event("Planning", 10, 11) with { Start = Now.AddDays(1).AddHours(2), End = Now.AddDays(1).AddHours(3) };
        var agenda = CalendarAgenda.Create([new CalendarSnapshot(Now.AddDays(-1), Now.AddDays(8),
            [new ProviderCalendar("work", "Work", [standup, Event("Design", 10.5, 11.5), tomorrow])])], Now, TimeZoneInfo.Utc);
        var opened = false;
        var card = ui.Render<TodayWeek>(parameters => parameters.Add(a => a.Agenda, agenda).Add(a => a.Time, Utc)
            .Add(a => a.OnCalendar, () => opened = true));

        Assert.Equal(5, card.FindAll(".week-strip button").Count);
        await card.Find("#today-week-days + div button").ClickAsync(new());
        Assert.Equal(7, card.FindAll(".week-strip button").Count);
        Assert.Equal("6", card.Find("meter").GetAttribute("value"));
        Assert.Contains("2 events", card.Find(".week-strip button").TextContent);
        Assert.Single(card.FindAll(".week-conflict"));
        Assert.Empty(card.FindAll(".agenda-day"));
        await card.FindAll(".week-strip button")[1].ClickAsync(new());
        Assert.Contains("Planning", card.Find("#today-week-detail").TextContent);
        Assert.DoesNotContain("Standup", card.Find("#today-week-detail").TextContent);
        await card.FindAll("button").Last().ClickAsync(new());
        Assert.True(opened);

        var timeline = ui.Render<TodayAgenda>(parameters => parameters.Add(a => a.Agenda, agenda).Add(a => a.Time, Utc).Add(a => a.Now, Now));
        Assert.Single(timeline.FindAll(".agenda-day"));
        Assert.Contains("Tomorrow · 1 event · First: Planning", timeline.Find(".today-agenda__tomorrow").TextContent);
    }

    [Fact]
    public async Task AgendaShowsItsPlaceholderWithoutAnAgenda()
    {
        await using var ui = new BunitContext();
        PaneCardTests.SetupPreferences(ui);

        var card = ui.Render<TodayAgenda>(parameters => parameters.Add(a => a.Placeholder, "Refreshing…").Add(a => a.Time, Utc));

        Assert.Equal("Refreshing…", card.Find("[data-state=no-agenda]").TextContent);
        Assert.Empty(card.FindAll(".agenda-day"));
    }

    [Fact]
    public async Task AgendaDayFlagsConflictsDeclinesAndFreeTime()
    {
        await using var ui = new BunitContext();
        PaneCardTests.SetupPreferences(ui);
        var declined = Event("Lunch", 10, 11) with { Response = "declined" };
        var agenda = CalendarAgenda.Create([new CalendarSnapshot(Now.AddDays(-1), Now.AddDays(8),
            [new ProviderCalendar("work", "Work", [Event("Standup", 10, 11), Event("Design", 10.5, 11.5),
                Event("Retro", 11.25, 12), Event("Touching event", 12, 12.5), declined])])], Now, TimeZoneInfo.Utc);
        var day = agenda.Days[0];

        var view = ui.Render<AgendaDayView>(parameters => parameters
            .Add(d => d.IdPrefix, "test-agenda").Add(d => d.Day, day).Add(d => d.Time, Utc).Add(d => d.Now, Now));
        await view.Find(".pane-card-list__toggle").ClickAsync(new());

        var overlap = Assert.Single(view.FindAll(".agenda-overlap"));
        Assert.Equal(3, overlap.QuerySelectorAll(".agenda-event").Length);
        Assert.Equal("Overlap", overlap.QuerySelector(".status-chip")?.TextContent);
        var declinedRow = view.Find(".agenda-event[data-declined]");
        Assert.Equal("Declined", declinedRow.QuerySelector(".status-chip")?.TextContent);
        Assert.Contains("Free", view.Find(".agenda-free").TextContent);
        Assert.StartsWith("Now", view.Find("ol > li").TextContent);
    }

    [Fact]
    public async Task NeedsYouShowsFiveRowsCanRevealTheSixthAndStillLinksToMail()
    {
        await using var ui = new BunitContext();
        PaneCardTests.SetupPreferences(ui);
        PaneDestination? destination = null;
        var message = new PaneInboxMessage(Gmail.Alias, "a", "sender@example.test", "", Now, false, null, null, "Reply");
        var messages = Enumerable.Range(0, 9).Select(i => message with { MessageId = i.ToString() }).ToArray();

        var card = ui.Render<TodayNeedsYou>(parameters => parameters
            .Add(c => c.Inbox, new PaneInboxToday([Gmail with { LastError = "Sync failed." }], new(PaneInboxGroup.NeedsYou, 9, messages)))
            .Add(c => c.Now, Now).Add(c => c.OnMail, value => destination = value));

        Assert.Equal(5, card.FindAll(".today-message").Count);
        Assert.Equal("Show all 6 (1 more)", card.Find(".pane-card-list__toggle").GetAttribute("aria-label"));
        Assert.Equal("9", card.Find(".pane-card__count").TextContent);
        Assert.Equal("(No subject)", card.Find(".today-message strong").TextContent);
        Assert.Equal("View all 9 in Mail", card.Find(".today-mail-link").TextContent);
        Assert.Contains("See Sources", card.Find(".today-card__warning").TextContent);
        await card.FindAll(".today-row-menu button").First(button => button.TextContent.Trim() == "Open in Mail").ClickAsync(new());
        Assert.Equal(PaneDestination.MailNeedsYou(Gmail.Alias, "0"), destination);
        await card.Find(".pane-card-list__toggle").ClickAsync(new());
        Assert.Equal(6, card.FindAll(".today-message").Count);
        await card.Find(".pane-card__toggle").ClickAsync(new());
        Assert.True(card.Find("#today-needs-you-heading-body").HasAttribute("hidden"));
        await card.Find(".pane-card__toggle").ClickAsync(new());
        Assert.Equal("Show fewer", card.Find(".pane-card-list__toggle").TextContent);
        await card.Find(".today-mail-link").ClickAsync(new());
        Assert.Equal(PaneDestination.MailNeedsYou(), destination);
    }

    [Fact]
    public async Task CalendarSourceDisablesRefreshWhileRunningAndReportsInclusionChanges()
    {
        await using var ui = new BunitContext();
        (string Calendar, bool Included)? change = null;
        var account = new CalendarAccount("outlook-1", "Alice Outlook", new CalendarSnapshot(Now, Now.AddDays(7),
            [new ProviderCalendar("work", "Work", [])]), ["work"], Now);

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
        new(id, "Today", id, status, 0, status.ToString(), Now, [], [], CalendarJobKinds.SyncCalendar, "outlook-1");
}
