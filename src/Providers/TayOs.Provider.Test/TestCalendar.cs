using Microsoft.Extensions.DependencyInjection;
using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Services;

namespace TayOs.Provider.Test;

internal sealed class TestCalendarLink : IFeatureProvider<IAccountFeatureContext>
{
    public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        if (context.ProviderRow<TestAccountBinding>() is { } binding)
            context.Bind<ICalendarReadFeature>(() => new TestCalendar(binding.User, context.Services.GetRequiredService<TimeProvider>()));
        return next();
    }
}

internal sealed class TestCalendar(ITayOsUser user, TimeProvider clock) : ICalendarReadFeature
{
    public async Task<ProviderCalendar[]> ReadCalendarsAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
    {
        await TestAccounts.RequireAvailableAsync(user, TestFeature.Calendar, ct);
        var now = clock.GetUtcNow();
        var hour = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero);
        var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var tomorrow = today.AddDays(1);
        var date = DateOnly.FromDateTime(today.UtcDateTime);
        CalendarEvent[] events =
        [
            new("sample-standup", null, "Sample: Project stand-up", hour.AddHours(1), hour.AddHours(1).AddMinutes(15),
                null, null, "busy", "accepted", false),
            new("sample-demo-day", null, "Sample: Dashboard demo day", today, tomorrow,
                date, date.AddDays(1), "free", "accepted", false),
            new("sample-focus-day", null, "Sample: Focus day", tomorrow, tomorrow.AddDays(1),
                date.AddDays(1), date.AddDays(2), "free", "accepted", false),
            new("sample-review", null, "Sample: Design review", tomorrow.AddDays(1).AddHours(15), tomorrow.AddDays(1).AddHours(16),
                null, null, "busy", "accepted", false) { Location = "Demo room" }
        ];
        return [new("sample-calendar", "Sample Calendar", [.. events.Where(entry => entry.Start < until && entry.End > from)])];
    }
}
