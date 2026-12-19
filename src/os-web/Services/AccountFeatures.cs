namespace TayOs.Services;

// Account features. Each is bound to one owner's account and owns auth through the binding's token source.
// Callers move to these features in follow-up stories (#291 calendar, #292 mail).

/// <summary>Reads Inbox changes from a cursor, like <see cref="IEmailProvider.ReadInboxChangesAsync"/>. It only issues provider reads.</summary>
internal interface IInboxChangesFeature
{
    Task<InboxChanges> ReadChangesAsync(string? cursor, bool entireInbox, CancellationToken ct);
}

/// <summary>Reads the account's calendars and their events in a window.</summary>
internal interface ICalendarReadFeature
{
    Task<OutlookCalendar[]> ReadCalendarsAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken ct);
}

/// <summary>
/// Moves one confirmed message for cleanup. Bound only when the owner enabled cleanup; the cleanup commit still checks the
/// grant revision and <c>CleanupEnabled</c>.
/// </summary>
internal interface IMailMoveFeature
{
    Task<CleanupWriteResult> MoveAsync(string messageId, string destinationId, CancellationToken ct);
}

internal sealed class InboxChangesFeature(AccountBinding binding,
    Func<HttpClient, InboxReadRequest, CancellationToken, Task<InboxChanges>> read) : IInboxChangesFeature
{
    public async Task<InboxChanges> ReadChangesAsync(string? cursor, bool entireInbox, CancellationToken ct) =>
        await read(binding.MailClient, new InboxReadRequest(binding.Mailbox, binding.Grant.Provider,
            await binding.Tokens.GetAsync(ct), cursor, entireInbox), ct);
}

internal sealed class CalendarReadFeature(AccountBinding binding, ICalendarReader reader) : ICalendarReadFeature
{
    public async Task<OutlookCalendar[]> ReadCalendarsAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken ct) =>
        await reader.ReadCalendarsAsync(binding.Mailbox,
            binding.Grant.Tokens with { AccessToken = await binding.Tokens.GetAsync(ct) }, from, until, ct);
}

internal sealed class MailMoveFeature(AccountBinding binding, IMailboxCleanupWriter writer) : IMailMoveFeature
{
    public async Task<CleanupWriteResult> MoveAsync(string messageId, string destinationId, CancellationToken ct) =>
        await writer.MoveAsync(binding.MailClient, binding.Grant.Provider, await binding.Tokens.GetAsync(ct),
            messageId, destinationId, ct);
}
