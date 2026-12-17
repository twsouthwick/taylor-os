using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.WebUtilities;
using TayOs.Services;

namespace TayOs.Tests;

internal sealed class FakeEmailProvider : IEmailProvider, IOutlookCalendarProvider
{
    private readonly Dictionary<EmailMailbox, Mailbox> _mailboxes = [];
    private readonly Dictionary<(Guid OwnerId, string Code), AuthCode> _codes = [];
    private readonly Dictionary<(Guid OwnerId, string Token), EmailMailbox> _grants = [];

    public int ExchangeAttempts { get; private set; }
    public List<(EmailMailbox Mailbox, string MessageId, string Destination)> AttemptedWrites { get; } = [];

    public EmailMailbox Seed(Guid owner, string subject, string displayName, params EmailMessage[] messages)
    {
        var mailbox = new EmailMailbox(owner, subject);
        _mailboxes.Add(mailbox, new Mailbox(new ProviderAccount(subject, displayName), messages.ToList()));
        return mailbox;
    }

    public void Authorize(string code, EmailMailbox mailbox, string challenge, string? scope = null) =>
        _codes.Add((mailbox.OwnerId, code), new AuthCode(mailbox, challenge, scope));

    public void SetFailure(EmailMailbox mailbox, EmailProviderFailure? failure) => _mailboxes[mailbox].Failure = failure;

    public void SeedCalendars(EmailMailbox mailbox, params OutlookCalendar[] calendars) => _mailboxes[mailbox].Calendars = calendars;

    public void SetCalendarFailure(EmailMailbox mailbox, EmailProviderFailure? failure) => _mailboxes[mailbox].CalendarFailure = failure;

    public Task<DelegatedTokens> RefreshGrantAsync(EmailMailbox mailbox, DelegatedTokens grant, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        GetMailbox(mailbox);
        return Task.FromResult(grant with { AccessToken = "synthetic-refreshed-access", ExpiresAtUtc = grant.ExpiresAtUtc.AddHours(1) });
    }

    public Task<OutlookCalendar[]> ReadCalendarsAsync(EmailMailbox mailbox, DelegatedTokens grant,
        DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var data = GetMailbox(mailbox);
        if (data.CalendarFailure is { } failure)
        {
            throw new EmailProviderException(failure);
        }
        return Task.FromResult(data.Calendars.Select(calendar => calendar with
        {
            Events = calendar.Events.Where(e => e.Start < until && e.End > from).ToArray()
        }).ToArray());
    }

    public Task<OAuthTokenResponse> ExchangeAsync(Guid ownerId, HttpClient client, OAuthOptions options,
        OAuthCodeExchangeContext exchange, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ExchangeAttempts++;
        if (!_codes.Remove((ownerId, exchange.Code), out var code)
            || exchange.Properties.GetString(OAuthConstants.CodeVerifierKey) is not { } verifier
            || WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))) != code.Challenge)
        {
            return Task.FromResult(OAuthTokenResponse.Failed(new InvalidOperationException("The fake rejected the code or PKCE verifier.")));
        }

        GetMailbox(code.Mailbox);
        var token = $"synthetic-access-{exchange.Code}";
        _grants.Add((ownerId, token), code.Mailbox);
        var values = new Dictionary<string, object>
        {
            ["access_token"] = token, ["refresh_token"] = $"synthetic-refresh-{exchange.Code}",
            ["token_type"] = "Bearer", ["expires_in"] = 3600
        };
        if (code.Scope is not null)
        {
            values.Add("scope", code.Scope);
        }
        return Task.FromResult(OAuthTokenResponse.Success(JsonSerializer.SerializeToDocument(values)));
    }

    public Task<ProviderAccount?> GetAccountAsync(Guid ownerId, HttpClient client, string endpoint, string accessToken, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(_grants.TryGetValue((ownerId, accessToken), out var mailbox) ? GetMailbox(mailbox).Profile : null);
    }

    public Task<IReadOnlyList<EmailMessage>> ListMessagesAsync(EmailMailbox mailbox, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<EmailMessage>>(GetMailbox(mailbox).Messages.ToArray());
    }

    public Task MoveMessageAsync(EmailMailbox mailbox, string messageId, string destinationFolder, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        AttemptedWrites.Add((mailbox, messageId, destinationFolder));
        var messages = GetMailbox(mailbox).Messages;
        var index = messages.FindIndex(m => m.Id == messageId);
        if (index < 0)
        {
            throw new InvalidOperationException("The synthetic message does not exist.");
        }
        messages[index] = messages[index] with { Folder = destinationFolder };
        return Task.CompletedTask;
    }

    private Mailbox GetMailbox(EmailMailbox key)
    {
        var mailbox = _mailboxes[key];
        if (mailbox.Failure is { } failure)
        {
            throw new EmailProviderException(failure);
        }
        return mailbox;
    }

    private sealed record AuthCode(EmailMailbox Mailbox, string Challenge, string? Scope);
    private sealed record Mailbox(ProviderAccount Profile, List<EmailMessage> Messages)
    {
        public EmailProviderFailure? Failure { get; set; }
        public OutlookCalendar[] Calendars { get; set; } = [];
        public EmailProviderFailure? CalendarFailure { get; set; }
    }
}
