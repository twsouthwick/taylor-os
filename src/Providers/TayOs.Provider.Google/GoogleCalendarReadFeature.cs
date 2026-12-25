namespace TayOs.Provider.Google;

internal sealed class GoogleCalendarReadFeature(IAccountFeatureContext context, HttpClient client) : ICalendarReadFeature
{
    private readonly GoogleCalendarProvider _reader = new(client, context.IsCurrentClient);

    public Task<ProviderCalendar[]> ReadCalendarsAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken ct) =>
        new CalendarTokenSource(context.Tokens).ReadWithRetryAsync(token => _reader.ReadCalendarsAsync(token, from, until, ct), ct);
}
