using System.Text.Json;
using TayOs.Models;

namespace TayOs.Services;

// Feature implementations shared by the account providers. Each is bound to one owner's account and owns auth through the
// binding's token source.

/// <summary>Reads Inbox changes with the account's token, refreshing a rejected token once and reading the page again.</summary>
internal abstract class InboxChangesFeature(AccountBinding binding) : IInboxChangesFeature
{
    public Task<InboxChanges> ReadChangesAsync(string? cursor, bool entireInbox, CancellationToken ct) =>
        binding.Tokens.ReadWithRetryAsync(token => ReadPageAsync(binding.Http, new InboxReadRequest(token, cursor, entireInbox), ct), ct);

    /// <summary>Reads one page with the token in <paramref name="request"/>.</summary>
    protected abstract Task<InboxChanges> ReadPageAsync(HttpClient client, InboxReadRequest request, CancellationToken ct);
}

internal sealed class GraphInboxChangesFeature(AccountBinding binding, TimeProvider time) : InboxChangesFeature(binding)
{
    protected override Task<InboxChanges> ReadPageAsync(HttpClient client, InboxReadRequest request, CancellationToken ct) =>
        GraphInboxReader.ReadAsync(client, request, time, ct);
}

internal sealed class GmailInboxChangesFeature(AccountBinding binding) : InboxChangesFeature(binding)
{
    protected override Task<InboxChanges> ReadPageAsync(HttpClient client, InboxReadRequest request, CancellationToken ct) =>
        GmailInboxReader.ReadAsync(client, request, ct);
}

/// <summary>A provider's calendar reader. It reads with the tokens it is given; <see cref="CalendarReadFeature"/> owns auth.</summary>
internal interface IProviderCalendarReader
{
    Task<ProviderCalendar[]> ReadCalendarsAsync(DelegatedTokens grant, DateTimeOffset from, DateTimeOffset until, CancellationToken ct);
}

internal sealed class ConversationFeature(AccountBinding binding, ConversationRead read) : IConversationFeature
{
    public async Task<IReadOnlyList<ConversationMessage>> ReadAsync(TriageThread thread, ProviderRequestCheck authorize,
        CancellationToken ct)
    {
        try
        {
            return await InboxConversationReader.ReadAsync(read, binding.Http, thread, TokenAsync, ct);
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired && binding.Tokens.CanRetryRejected)
        {
            await authorize(ct);
            await binding.Tokens.RefreshAsync(ct);
            return await InboxConversationReader.ReadAsync(read, binding.Http, thread, TokenAsync, ct);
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

/// <summary>
/// Reads calendars with the account's token, refreshing a rejected token once. An unreadable token response fails as
/// <see cref="CalendarPayloadException"/> at stage <c>token</c>.
/// </summary>
internal sealed class CalendarReadFeature(AccountBinding binding, IProviderCalendarReader reader) : ICalendarReadFeature
{
    public Task<ProviderCalendar[]> ReadCalendarsAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken ct) =>
        new CalendarTokenSource(binding.Tokens).ReadWithRetryAsync(token =>
            reader.ReadCalendarsAsync(binding.Grant.Tokens with { AccessToken = token }, from, until, ct), ct);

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
        var result = await writer.MoveAsync(binding.Http, token, messageId, destinationId, ct);
        if (result == CleanupWriteResult.ReconnectRequired && binding.Tokens.CanRetryRejected)
        {
            // A rejected token made no change, so one retry with a refreshed token is safe once the caller rechecks.
            token = await binding.Tokens.RefreshAsync(ct);
            if (!await authorize(true, ct))
            {
                return null;
            }
            result = await writer.MoveAsync(binding.Http, token, messageId, destinationId, ct);
        }
        return result;
    }
}
