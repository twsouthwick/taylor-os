using TayOs.Services;
using Xunit;

namespace TayOs.Core.Tests;

[Trait("Category", "Unit")]
public sealed class CalendarAgendaTests
{
    private static readonly DateTimeOffset Monday = new(2026, 3, 9, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ConflictsUseOwnResponseAndAvailabilityAndDeduplicateMeetingCopies()
    {
        // Arrange
        var accepted = Event("accepted", 10, 12) with { MeetingId = "meeting" };
        var copy = accepted with { Id = "copy", Response = "declined" };
        var organizer = Event("organizer", 11, 13) with { Response = "organizer" };
        var declined = Event("declined", 10, 13) with { Response = "declined" };
        var free = Event("free", 10, 13) with { Availability = "free" };
        var cancelled = Event("cancelled", 10, 13) with { IsCancelled = true };
        var next = Event("next", 13, 14);
        var distinct = Event("accepted", 10, 12) with { Id = "other", MeetingId = "other-meeting" };

        // Act
        var agenda = CalendarAgenda.Create([Snapshot(copy, accepted, organizer, declined, free, cancelled, next, distinct)], Monday, TimeZoneInfo.Utc);

        // Assert
        Assert.Equal(6, agenda.Days[0].Events.Length);
        Assert.Contains(declined, agenda.Days[0].Events);
        Assert.DoesNotContain(cancelled, agenda.Days[0].Events);
        Assert.DoesNotContain(copy, agenda.Days[0].Events);
        Assert.Equal(3, agenda.Conflicts.Length);
        Assert.Contains(agenda.Conflicts, c => c.First == accepted && c.Second == organizer);
        Assert.DoesNotContain(agenda.Conflicts, c => c.First == next || c.Second == next);
    }

    [Fact]
    public void FreeTimeClipsToNowAndWorkingHoursAndDoesNotTreatAnAllDayBannerAsBusy()
    {
        // Arrange
        var snapshot = SnapshotWithAllDayBanner();

        // Act
        var agenda = CalendarAgenda.Create([snapshot], Monday.AddHours(10.5), TimeZoneInfo.Utc);

        // Assert
        Assert.Equal(new CalendarSlot(Monday.AddHours(12), Monday.AddHours(15)), Assert.Single(agenda.Days[0].FreeTime));
        Assert.Equal(4, agenda.Days[0].Events.Length);
        Assert.Empty(agenda.Days[5].FreeTime);
        Assert.Empty(agenda.Days[6].FreeTime);
    }

    [Fact]
    public void IncompleteCoverageKeepsKnownEventsButDoesNotReportFreeTime()
    {
        // Arrange
        var snapshot = SnapshotWithAllDayBanner();

        // Act
        var partial = CalendarAgenda.Create([snapshot, null], Monday, TimeZoneInfo.Utc);

        // Assert
        Assert.False(partial.HasCoverage);
        Assert.Equal(4, partial.Days[0].Events.Length);
        Assert.All(partial.Days, day => Assert.Empty(day.FreeTime));
    }

    [Fact]
    public void ViewerDateAndWorkingHoursFollowTheDstTransitionWithoutShiftingAllDayDates()
    {
        // Arrange
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var now = new DateTimeOffset(2026, 3, 7, 2, 0, 0, TimeSpan.Zero); // Friday in the viewer's zone.
        var friday = new DateOnly(2026, 3, 6);
        var banner = Event("banner", -72, -48) with { AllDayStart = friday, AllDayEnd = friday.AddDays(1) };
        // Act
        var agenda = CalendarAgenda.Create([Snapshot(banner)], now, zone);

        // Assert
        Assert.Equal(friday, agenda.Days[0].Date);
        Assert.Equal(banner, Assert.Single(agenda.Days[0].Events));
        Assert.Empty(agenda.Days[1].Events);
        Assert.Empty(agenda.Days[0].FreeTime);
        var monday = Assert.Single(agenda.Days[3].FreeTime);
        Assert.Equal(Monday.AddHours(16), monday.Start);
        Assert.Equal(Monday.AddDays(1), monday.End);
    }

    [Fact]
    public void FloatingTimesUseViewerWallClockForBusyIntervals()
    {
        // Arrange
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var floating = Event("floating", 10, 11) with { IsFloating = true };
        // Act
        var agenda = CalendarAgenda.Create([Snapshot(floating, Event("fixed", 17, 18))], Monday.AddHours(8), zone);

        // Assert
        var conflict = Assert.Single(agenda.Conflicts);
        Assert.Equal(conflict.First.Start, conflict.Second.Start);
        Assert.Equal(Monday.AddHours(17), conflict.First.Start);
        Assert.Equal(10, TimeZoneInfo.ConvertTime(conflict.First.Start, zone).Hour);
    }

    private static CalendarSnapshot SnapshotWithAllDayBanner() =>
        Snapshot(Event("before work", 8, 10), Event("overlap", 9, 12), Event("later", 15, 18),
            Event("banner", 0, 24) with { AllDayStart = new(2026, 3, 9), AllDayEnd = new(2026, 3, 10) });

    private static CalendarSnapshot Snapshot(params CalendarEvent[] events) =>
        new(Monday.AddDays(-7), Monday.AddDays(9), [new("calendar", "Calendar", events)]);

    private static CalendarEvent Event(string title, int start, int end) =>
        new(title, null, title, Monday.AddHours(start), Monday.AddHours(end), null, null, "busy", "accepted", false);
}
