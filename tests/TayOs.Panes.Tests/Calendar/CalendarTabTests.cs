using System.Security.Claims;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Calendar;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Calendar;

[Trait("Category", "Unit")]
public sealed class CalendarTabTests
{
    [Fact]
    public async Task OnlyCalendarsThatSupportChangesAreOffered()
    {
        var owner = Guid.NewGuid();
        var snapshot = new CalendarSnapshot(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(7), []);
        var source = Substitute.For<ICalendarPaneSource>();
        source.ReadAsync(owner, Arg.Any<CancellationToken>()).Returns(
        [
            new("outlook", "Work", snapshot with { Calendars = [new("work-calendar", "Calendar", [])] }, [], null) { SupportsChanges = true },
            new("gmail", "Personal", snapshot with { Calendars = [new("primary", "Google calendar", [])] }, [], null)
        ]);
        await using var ui = new BunitContext();
        ui.Services.AddSingleton(Substitute.For<IPaneFailures>());
        ui.Services.AddSingleton(source);
        ui.Services.AddSingleton(Substitute.For<IAgentOrchestratorService>());
        ui.Services.AddSingleton(TimeProvider.System);
        ui.Services.AddSingleton<ILogger<CalendarTab>>(NullLogger<CalendarTab>.Instance);
        ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));

        var tab = ui.Render<CalendarTab>(parameters => parameters.Add(c => c.Context, new PaneViewContext([], null, default, default)));

        tab.WaitForAssertion(() =>
        {
            Assert.Contains("Work / Calendar", tab.Markup);
            Assert.DoesNotContain("Google calendar", tab.Markup);
        });
    }
}
