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
    /// <summary>
    /// Sends the move. <paramref name="authorize"/> runs after the access token is obtained or renewed and just before each
    /// send, with <c>true</c> for the retry, so the caller can recheck the grant, lease and message; a token renewal can
    /// outlast a reconnect or a change to cleanup. A rejected token is refreshed and the move sent once more; other results,
    /// including <see cref="CleanupWriteResult.Unknown"/>, are never retried.
    /// </summary>
    /// <returns>The provider's result, or null when <paramref name="authorize"/> declined and nothing was sent.</returns>
    Task<CleanupWriteResult?> MoveAsync(string messageId, string destinationId, Func<bool, CancellationToken, Task<bool>> authorize,
        CancellationToken ct);
}

internal sealed class InboxChangesFeature(AccountBinding binding,
    Func<HttpClient, InboxReadRequest, CancellationToken, Task<InboxChanges>> read) : IInboxChangesFeature
{
    public Task<InboxChanges> ReadChangesAsync(string? cursor, bool entireInbox, CancellationToken ct) =>
        binding.ReadWithRetryAsync(token => read(binding.MailClient,
            new InboxReadRequest(binding.Mailbox, binding.Grant.Provider, token, cursor, entireInbox), ct), ct);
}

internal sealed class CalendarReadFeature(AccountBinding binding, ICalendarReader reader) : ICalendarReadFeature
{
    public Task<OutlookCalendar[]> ReadCalendarsAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken ct) =>
        binding.ReadWithRetryAsync(token => reader.ReadCalendarsAsync(binding.Mailbox,
            binding.Grant.Tokens with { AccessToken = token }, from, until, ct), ct);
}

internal sealed class MailMoveFeature(AccountBinding binding, IMailboxCleanupWriter writer) : IMailMoveFeature
{
    public async Task<CleanupWriteResult?> MoveAsync(string messageId, string destinationId,
        Func<bool, CancellationToken, Task<bool>> authorize, CancellationToken ct)
    {
        var token = await binding.Tokens.GetAsync(ct);
        if (!await authorize(false, ct))
        {
            return null;
        }
        var result = await writer.MoveAsync(binding.MailClient, binding.Grant.Provider, token, messageId, destinationId, ct);
        if (result == CleanupWriteResult.ReconnectRequired && binding.Tokens.CanRetryRejected)
        {
            // A rejected token made no change, so one retry with a refreshed token is safe once the caller rechecks.
            token = await binding.Tokens.RefreshAsync(ct);
            if (!await authorize(true, ct))
            {
                return null;
            }
            result = await writer.MoveAsync(binding.MailClient, binding.Grant.Provider, token, messageId, destinationId, ct);
        }
        return result;
    }
}

internal static class AccountBindingReads
{
    /// <summary>Runs a provider read, refreshing a rejected token once and retrying, as Inbox sync does.</summary>
    public static async Task<T> ReadWithRetryAsync<T>(this AccountBinding binding, Func<string, Task<T>> read, CancellationToken ct)
    {
        var token = await binding.Tokens.GetAsync(ct);
        try
        {
            return await read(token);
        }
        catch (EmailProviderException ex) when (ex.Failure == EmailProviderFailure.ReconnectRequired && binding.Tokens.CanRetryRejected)
        {
            return await read(await binding.Tokens.RefreshAsync(ct));
        }
    }
}
