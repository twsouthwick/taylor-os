using System.Text.Json;
using TayOs.Models;

namespace TayOs.Services;

// Account features. Each is bound to one owner's account and owns auth through the binding's token source.

/// <summary>
/// Reads Inbox changes from a cursor: Graph delta or Gmail history, or a full snapshot without one. It only issues provider
/// reads. A rejected token is refreshed once and the page read again.
/// </summary>
internal interface IInboxChangesFeature
{
    Task<InboxChanges> ReadChangesAsync(string? cursor, bool entireInbox, CancellationToken ct);
}

/// <summary>Reads a whole conversation for Inbox triage with read-only requests.</summary>
internal interface IConversationFeature
{
    /// <summary>
    /// Reads <paramref name="thread"/>'s conversation. <paramref name="authorize"/> runs before and after each access token is
    /// obtained, so the caller can recheck its attempt before every request. A rejected token is refreshed once, after
    /// <paramref name="authorize"/> runs again, and the conversation read again.
    /// </summary>
    /// <exception cref="JobFailedException">The conversation couldn't be read in full.</exception>
    Task<IReadOnlyList<ConversationMessage>> ReadAsync(TriageThread thread, Func<CancellationToken, Task> authorize, CancellationToken ct);
}

/// <summary>Links to one message in the provider's web mail. Bound only where the provider has a stable link.</summary>
internal interface IMessageLinkFeature
{
    /// <summary>The web mail address for <paramref name="messageId"/>, a provider message ID from Inbox sync.</summary>
    string WebLink(string messageId);
}

/// <summary>A provider's Inbox read with the account's current access token.</summary>
internal delegate Task<InboxChanges> InboxRead(HttpClient client, InboxReadRequest request, CancellationToken ct);

/// <summary>
/// Reads the account's calendars and their events in a window with read-only requests. A rejected token is refreshed once
/// and the read retried; an unreadable token response fails as <see cref="CalendarPayloadException"/> at stage <c>token</c>.
/// </summary>
internal interface ICalendarReadFeature
{
    Task<ProviderCalendar[]> ReadCalendarsAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken ct);
}

/// <summary>
/// Previews and applies reviewed calendar changes. Bound only where the provider supports calendar writes (Outlook today)
/// and the account's calendar grant includes them. Feature presence is a snapshot: each write still runs the caller's guard.
/// </summary>
internal interface ICalendarWriteFeature
{
    /// <summary>
    /// Reads the destination calendar, and for an import the <paramref name="source"/> account's calendar, and returns the
    /// exact changes. It only issues reads. <paramref name="source"/> is null for a clear and may be this feature.
    /// </summary>
    Task<CalendarChangeSet> PreviewAsync(CalendarChangeRequest request, ICalendarWriteFeature? source, CancellationToken ct);

    /// <summary>
    /// Applies one reviewed change. <paramref name="beforeWrite"/> runs just before the write is sent and its result is held
    /// until the provider answers. A write is sent once and never retried.
    /// </summary>
    /// <returns>The created event's ID, or null when the change didn't create one.</returns>
    Task<string?> ApplyAsync(CalendarSelection destination, CalendarChange change, IReadOnlyDictionary<string, string> created,
        Func<CancellationToken, Task<IAsyncDisposable>> beforeWrite, CancellationToken ct);
}

/// <summary>A provider's calendar read with the account's current tokens.</summary>
internal delegate Task<ProviderCalendar[]> CalendarRead(DelegatedTokens grant, DateTimeOffset from, DateTimeOffset until,
    CancellationToken ct);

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

internal sealed class InboxChangesFeature(AccountBinding binding, InboxRead read) : IInboxChangesFeature
{
    public Task<InboxChanges> ReadChangesAsync(string? cursor, bool entireInbox, CancellationToken ct) =>
        binding.Tokens.ReadWithRetryAsync(token => read(binding.MailClient, new InboxReadRequest(token, cursor, entireInbox), ct), ct);
}

internal sealed class ConversationFeature(AccountBinding binding, ConversationRead read) : IConversationFeature
{
    public async Task<IReadOnlyList<ConversationMessage>> ReadAsync(TriageThread thread, Func<CancellationToken, Task> authorize,
        CancellationToken ct)
    {
        try
        {
            return await InboxConversationReader.ReadAsync(read, binding.MailClient, thread, TokenAsync, ct);
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired && binding.Tokens.CanRetryRejected)
        {
            await authorize(ct);
            await binding.Tokens.RefreshAsync(ct);
            return await InboxConversationReader.ReadAsync(read, binding.MailClient, thread, TokenAsync, ct);
        }

        async Task<string> TokenAsync(CancellationToken token)
        {
            await authorize(token);
            var access = await binding.Tokens.GetAsync(token);
            await authorize(token);
            return access;
        }
    }
}

internal sealed class CalendarReadFeature(AccountBinding binding, CalendarRead read) : ICalendarReadFeature
{
    public Task<ProviderCalendar[]> ReadCalendarsAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken ct) =>
        new CalendarTokenSource(binding.Tokens).ReadWithRetryAsync(token =>
            read(binding.Grant.Tokens with { AccessToken = token }, from, until, ct), ct);

    /// <summary>Reports an unreadable token response as unreadable calendar data rather than as a revoked grant.</summary>
    private sealed class CalendarTokenSource(IAccessTokenSource tokens) : IAccessTokenSource
    {
        public bool CanRetryRejected => tokens.CanRetryRejected;
        public Task<string> GetAsync(CancellationToken ct) => TranslateAsync(tokens.GetAsync(ct));
        public Task<string> RefreshAsync(CancellationToken ct) => TranslateAsync(tokens.RefreshAsync(ct));

        private static async Task<string> TranslateAsync(Task<string> token)
        {
            try
            {
                return await token;
            }
            catch (JsonException)
            {
                throw new CalendarPayloadException("token", "$");
            }
            catch (AccountProviderException ex) when (ex.InvalidTokenResponsePath is { } path)
            {
                throw new CalendarPayloadException("token", path);
            }
        }
    }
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
        var result = await writer.MoveAsync(binding.MailClient, token, messageId, destinationId, ct);
        if (result == CleanupWriteResult.ReconnectRequired && binding.Tokens.CanRetryRejected)
        {
            // A rejected token made no change, so one retry with a refreshed token is safe once the caller rechecks.
            token = await binding.Tokens.RefreshAsync(ct);
            if (!await authorize(true, ct))
            {
                return null;
            }
            result = await writer.MoveAsync(binding.MailClient, token, messageId, destinationId, ct);
        }
        return result;
    }
}

internal static class AccountBindingReads
{
    /// <summary>Runs a provider read, refreshing a rejected token once and retrying, as Inbox sync does.</summary>
    public static async Task<T> ReadWithRetryAsync<T>(this IAccessTokenSource tokens, Func<string, Task<T>> read, CancellationToken ct)
    {
        var token = await tokens.GetAsync(ct);
        try
        {
            return await read(token);
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired && tokens.CanRetryRejected)
        {
            return await read(await tokens.RefreshAsync(ct));
        }
    }
}
