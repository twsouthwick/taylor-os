namespace TayOs.Google;

internal sealed class GoogleCalendarReadFeature(AccountBinding binding, HttpClient client) : ICalendarReadFeature
{
    private readonly GoogleCalendarProvider _reader = new(client, binding.IsCurrentClient);

    public Task<ProviderCalendar[]> ReadCalendarsAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken ct) =>
        new CalendarTokenSource(binding.Tokens).ReadWithRetryAsync(token => _reader.ReadCalendarsAsync(token, from, until, ct), ct);
}
