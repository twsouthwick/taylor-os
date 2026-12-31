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
    public async Task DayAgendaShowsOnlyToday()
    {
        // Arrange
        await using var ui = new BunitContext();
        PaneCardTests.SetupPreferences(ui);
        var tomorrow = Event("Planning", 10, 11) with { Start = Now.AddDays(1).AddHours(2), End = Now.AddDays(1).AddHours(3) };
        var agenda = CalendarAgenda.Create([new CalendarSnapshot(Now.AddDays(-1), Now.AddDays(8),
            [new ProviderCalendar("work", "Work", [Event("Standup", 10, 11), tomorrow])])], Now, TimeZoneInfo.Utc);

        // Act
        var timeline = ui.Render<TodayDayAgenda>(parameters => parameters.Add(a => a.Agenda, agenda).Add(a => a.Time, Utc).Add(a => a.Now, Now));

        // Assert
        Assert.Single(timeline.FindAll(".agenda-day"));
        Assert.Contains("Standup", timeline.Markup);
        Assert.DoesNotContain("Planning", timeline.Markup);
        Assert.DoesNotContain("Tomorrow", timeline.Markup);
    }

    [Fact]
    public async Task AgendaShowsItsPlaceholderWithoutAnAgenda()
    {
        // Arrange
        await using var ui = new BunitContext();
        PaneCardTests.SetupPreferences(ui);

        // Act
        var card = ui.Render<TodayAgenda>(parameters => parameters.Add(a => a.Placeholder, "Refreshing…").Add(a => a.Time, Utc));

        // Assert
        Assert.Equal("Refreshing…", card.Find("[data-state=no-agenda]").TextContent);
        Assert.Empty(card.FindAll(".agenda-day"));
    }

    [Fact]
    public async Task AgendaDayFlagsConflictsDeclinesAndFreeTime()
    {
        // Arrange
        await using var ui = new BunitContext();
        PaneCardTests.SetupPreferences(ui);
        var declined = Event("Lunch", 10, 11) with { Response = "declined" };
        var agenda = CalendarAgenda.Create([new CalendarSnapshot(Now.AddDays(-1), Now.AddDays(8),
            [new ProviderCalendar("work", "Work", [Event("Standup", 10, 11), Event("Design", 10.5, 11.5),
                Event("Retro", 11.25, 12), Event("Touching event", 12, 12.5), declined])])], Now, TimeZoneInfo.Utc);
        var day = agenda.Days[0];

        var view = ui.Render<AgendaDayView>(parameters => parameters
            .Add(d => d.IdPrefix, "test-agenda").Add(d => d.Day, day).Add(d => d.Time, Utc).Add(d => d.Now, Now));

        // Act
        await view.Find(".pane-card-list__toggle").ClickAsync(new());

        // Assert
        var overlap = Assert.Single(view.FindAll(".agenda-overlap"));
        Assert.Equal(3, overlap.QuerySelectorAll(".agenda-event").Length);
        Assert.Equal("Overlap", overlap.QuerySelector(".status-chip")?.TextContent);
        var declinedRow = view.Find(".agenda-event[data-declined]");
        Assert.Equal("Declined", declinedRow.QuerySelector(".status-chip")?.TextContent);
        Assert.Contains("Free", view.Find(".agenda-free").TextContent);
        Assert.StartsWith("Now", view.Find("ol > li").TextContent);
    }

    [Fact]
    public async Task NeedsYouShowsFiveRowsAndLinksToTheFullMailList()
    {
        // Arrange
        await using var ui = new BunitContext();
        PaneCardTests.SetupPreferences(ui);

        // Act
        var card = RenderNeedsYou(ui, _ => { });

        // Assert
        Assert.Equal(5, card.FindAll(".today-message").Count);
        Assert.Equal("Show all 6 (1 more)", card.Find(".pane-card-list__toggle").GetAttribute("aria-label"));
        Assert.Equal("9", card.Find(".pane-card__count").TextContent);
        Assert.Equal("(No subject)", card.Find(".today-message strong").TextContent);
        Assert.Equal("View all 9 in Mail", card.Find(".today-mail-link").TextContent);
    }

    [Fact]
    public async Task NeedsYouCanRevealTheSixthRow()
    {
        // Arrange
        await using var ui = new BunitContext();
        PaneCardTests.SetupPreferences(ui);
        var card = RenderNeedsYou(ui, _ => { });

        // Act
        await card.Find(".pane-card-list__toggle").ClickAsync(new());

        // Assert
        Assert.Equal(6, card.FindAll(".today-message").Count);
    }

    [Fact]
    public async Task NeedsYouHidesItsBodyWhenCollapsed()
    {
        // Arrange
        await using var ui = new BunitContext();
        PaneCardTests.SetupPreferences(ui);
        var card = RenderNeedsYou(ui, _ => { });

        // Act
        await card.Find(".pane-card__toggle").ClickAsync(new());

        // Assert
        Assert.True(card.Find("#today-needs-you-heading-body").HasAttribute("hidden"));
    }

    [Fact]
    public async Task ReopeningNeedsYouPreservesItsExpandedRowList()
    {
        // Arrange
        await using var ui = new BunitContext();
        PaneCardTests.SetupPreferences(ui);
        var card = RenderNeedsYou(ui, _ => { });
        await card.Find(".pane-card-list__toggle").ClickAsync(new());
        await card.Find(".pane-card__toggle").ClickAsync(new());

        // Act
        await card.Find(".pane-card__toggle").ClickAsync(new());

        // Assert
        Assert.Equal("Show fewer", card.Find(".pane-card-list__toggle").TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NeedsYouOpensTheSelectedMailDestination(bool openMessage)
    {
        // Arrange
        await using var ui = new BunitContext();
        PaneCardTests.SetupPreferences(ui);
        PaneDestination? destination = null;
        var card = RenderNeedsYou(ui, value => destination = value);
        var button = openMessage
            ? card.FindAll(".today-row-menu button").First(button => button.TextContent.Trim() == "Open in Mail")
            : card.Find(".today-mail-link");

        // Act
        await button.ClickAsync(new());

        // Assert
        Assert.Equal(openMessage ? PaneDestination.MailAnalysisMessage(Gmail.Alias, "0") : PaneDestination.MailNeedsYou(), destination);
    }

    private static IRenderedComponent<TodayNeedsYou> RenderNeedsYou(BunitContext ui, Action<PaneDestination> openMail)
    {
        var message = new PaneInboxMessage(Gmail.Alias, "a", "sender@example.test", "", Now, false, null, null, "Reply");
        var messages = Enumerable.Range(0, 9).Select(i => message with { MessageId = i.ToString() }).ToArray();
        return ui.Render<TodayNeedsYou>(parameters => parameters
            .Add(c => c.Inbox, new PaneInboxToday([Gmail], new(PaneInboxGroup.NeedsYou, 9, messages)))
            .Add(c => c.Now, Now).Add(c => c.OnMail, openMail));
    }

    [Fact]
    public async Task CalendarSourceShowsTheRunningRefreshAndOffersNoCalendarSelection()
    {
        // Arrange
        await using var ui = new BunitContext();
        var account = new CalendarAccount("outlook-1", "Alice Outlook", new CalendarSnapshot(Now, Now.AddDays(7),
            [new ProviderCalendar("work", "Work", [])]), ["work"], Now);

        // Act
        var source = ui.Render<CalendarSource>(parameters => parameters
            .Add(s => s.Account, account).Add(s => s.Time, Utc).Add(s => s.Job, Job("cal", WorkItemStatus.Running)));

        // Assert
        Assert.Equal("Alice Outlook", source.Find("legend").TextContent);
        Assert.Contains("Running", source.Markup);
        Assert.Empty(source.FindAll("input"));
    }

    [Fact]
    public async Task InboxSourceShowsTheLastError()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var source = ui.Render<InboxSource>(parameters => parameters
            .Add(s => s.Mailbox, Gmail with { LastError = "Sync failed." }).Add(s => s.Time, Utc));

        // Assert
        Assert.Equal("Alice Gmail (Gmail)", source.Find("legend").TextContent);
        Assert.Contains("Sync failed. Showing the last successful sync.", source.Markup);
    }

    private static CalendarEvent Event(string title, double start, double end) =>
        new(title, null, title, Now.AddHours(start - 8), Now.AddHours(end - 8), null, null, "busy", "accepted", false);

    private static WorkItemProgress Job(string id, WorkItemStatus status) =>
        new(id, "Today", id, status, 0, status.ToString(), Now, [], [], CalendarJobKinds.SyncCalendar, "outlook-1");
}
