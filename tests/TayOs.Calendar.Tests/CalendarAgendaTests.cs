using TayOs.Services;
using Xunit;
using static TayOs.Calendar.Tests.CalendarTestHost;

namespace TayOs.Calendar.Tests;

[Trait("Category", "Unit")]
public sealed class CalendarAgendaTests
{
    [Fact]
    public async Task ExcludingACalendarHidesItAndRevokesItsAgentGrant()
    {
        // Arrange
        await using var test = await CreateAsync();
        var alias = test.Connect("work");
        await test.RunAsync(Sync(alias), alias);
        var scope = test.User.CalendarAgentScope;
        Assert.NotNull(await scope.ResolveAsync(alias, "primary", default));

        // Act
        var excluded = await test.Agenda.SetIncludedAsync(alias, "primary", included: false, default);

        // Assert
        Assert.True(excluded);
        Assert.Null(await test.Agenda.ReadIncludedCalendarAsync(alias, "primary", default));
        Assert.Null(await scope.ResolveAsync(alias, "primary", default));
        var account = Assert.Single(await test.Agenda.ReadAsync(default));
        Assert.Single(account.Snapshot!.Calendars);
        Assert.Empty(account.Included!.Calendars);
        Assert.Contains((test.Owner, CalendarTopics.Calendar(alias)), test.Changes.Published);
    }

    [Fact]
    public async Task IncludingACalendarAgainGivesItANewSelectionRevision()
    {
        // Arrange
        await using var test = await CreateAsync();
        var alias = test.Connect("work");
        await test.RunAsync(Sync(alias), alias);
        var first = Assert.IsType<CalendarReadSelection>(await test.Agenda.ReadIncludedCalendarAsync(alias, "primary", default));
        Assert.True(await test.Agenda.SetIncludedAsync(alias, "primary", included: false, default));

        // Act
        var included = await test.Agenda.SetIncludedAsync(alias, "primary", included: true, default);

        // Assert
        Assert.True(included);
        var again = Assert.IsType<CalendarReadSelection>(await test.Agenda.ReadIncludedCalendarAsync(alias, "primary", default));
        Assert.NotEqual(first.Revision, again.Revision);
        var grant = Assert.IsType<CalendarAgentGrant>(await test.User.CalendarAgentScope.ResolveAsync(alias, "primary", default));
        Assert.Equal(again.Revision, grant.SelectionRevision);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("")]
    public async Task ACalendarMissingFromTheCachedAgendaCannotBeSelected(string calendarId)
    {
        // Arrange
        await using var test = await CreateAsync();
        var alias = test.Connect("work");
        await test.RunAsync(Sync(alias), alias);
        var published = test.Changes.Published.Count;

        // Act
        var changed = await test.Agenda.SetIncludedAsync(alias, calendarId, included: false, default);

        // Assert
        Assert.False(changed);
        Assert.Empty(Assert.Single(await test.Agenda.ReadAsync(default)).Excluded);
        Assert.Equal(published, test.Changes.Published.Count);
    }
}
