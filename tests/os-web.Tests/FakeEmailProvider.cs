using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using TayOs.Services;

namespace TayOs.Tests;

internal sealed class FakeEmailProvider : IEmailProvider
{
    private readonly Dictionary<EmailMailbox, Mailbox> _mailboxes = [];
    private readonly Dictionary<(Guid OwnerId, string Code), AuthCode> _codes = [];
    private readonly Dictionary<(Guid OwnerId, string Token), EmailMailbox> _grants = [];

    public int ExchangeAttempts { get; private set; }
    public List<(EmailMailbox Mailbox, string MessageId, string Destination)> AttemptedWrites { get; } = [];
    public List<(EmailMailbox Mailbox, string? Cursor, string AccessToken)> InboxReads { get; } = [];
    public int InboxPageSize { get; set; } = 50;

    /// <summary>Access tokens the fake rejects as expired, like a provider's 401.</summary>
    public HashSet<string> RejectedAccessTokens { get; } = new(StringComparer.Ordinal);

    /// <summary>Runs before each Inbox read so a test can act while a sync is in progress.</summary>
    public Func<InboxReadRequest, CancellationToken, Task>? BeforeInboxRead { get; set; }

    public EmailMailbox Seed(Guid owner, string subject, string displayName, params EmailMessage[] messages)
    {
        var mailbox = new EmailMailbox(owner, subject);
        _mailboxes.Add(mailbox, new Mailbox(new ProviderAccount(subject, displayName), messages.ToList()));
        return mailbox;
    }

    public void Authorize(string code, EmailMailbox mailbox, string challenge, string? scope = null) =>
        _codes.Add((mailbox.OwnerId, code), new AuthCode(mailbox, challenge, scope));

    public void SetFailure(EmailMailbox mailbox, AccountProviderFailure? failure) => _mailboxes[mailbox].Failure = failure;

    public void SeedCalendars(EmailMailbox mailbox, params ProviderCalendar[] calendars) => _mailboxes[mailbox].Calendars = calendars;

    public void SetCalendarFailure(EmailMailbox mailbox, AccountProviderFailure? failure) => _mailboxes[mailbox].CalendarFailure = failure;

    public Task<ProviderCalendar[]> ReadCalendarsAsync(EmailMailbox mailbox, DelegatedTokens grant,
        DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var data = GetMailbox(mailbox);
        if (data.CalendarFailure is { } failure)
        {
            throw new AccountProviderException(failure);
        }
        return Task.FromResult(data.Calendars.Select(calendar => calendar with
        {
            Events = calendar.Events.Where(e => e.Start < until && e.End > from).ToArray()
        }).ToArray());
    }

    /// <summary>Adds or replaces Inbox messages and records the change for incremental reads.</summary>
    public void Deliver(EmailMailbox mailbox, params InboxMessage[] messages)
    {
        var state = _mailboxes[mailbox];
        foreach (var message in messages)
        {
            state.Inbox[message.Id] = message;
            state.Log.Add((++state.Sequence, message.Id));
        }
    }

    public void RemoveFromInbox(EmailMailbox mailbox, string id)
    {
        var state = _mailboxes[mailbox];
        state.Inbox.Remove(id);
        state.Log.Add((++state.Sequence, id));
    }

    /// <summary>Makes every saved cursor for the mailbox invalid, like an expired delta or history ID.</summary>
    public void ExpireCursors(EmailMailbox mailbox) => _mailboxes[mailbox].Epoch++;

    /// <summary>Lets <paramref name="pages"/> more Inbox reads succeed, then fails once with <paramref name="failure"/>.</summary>
    public void FailInboxReadAfter(EmailMailbox mailbox, int pages, AccountProviderFailure failure) =>
        _mailboxes[mailbox].PendingFailure = (pages, failure);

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

    public async Task<InboxChanges> ReadInboxChangesAsync(HttpClient client, InboxReadRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        InboxReads.Add((request.Mailbox, request.Cursor, request.AccessToken));
        if (BeforeInboxRead is { } before)
        {
            await before(request, ct);
        }
        if (RejectedAccessTokens.Contains(request.AccessToken))
        {
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        }
        var state = GetMailbox(request.Mailbox);
        if (state.PendingFailure is { } pending)
        {
            state.PendingFailure = pending.Pages == 0 ? null : (pending.Pages - 1, pending.Failure);
            if (pending.Pages == 0)
            {
                throw new AccountProviderException(pending.Failure);
            }
        }

        // Cursors: null (snapshot), "fake:{epoch}:{seq}" (incremental) or "page:{epoch}:{seq}:{offset}:{full}".
        long since = 0;
        var offset = 0;
        var full = request.Cursor is null;
        if (request.Cursor is { } cursor)
        {
            var parts = cursor.Split(':');
            if (parts.Length < 3 || int.Parse(parts[1]) != state.Epoch)
            {
                throw new AccountProviderException(AccountProviderFailure.CursorExpired);
            }
            since = long.Parse(parts[2]);
            if (parts[0] == "page")
            {
                offset = int.Parse(parts[3]);
                full = parts[4] == "full";
            }
        }

        var entries = full
            ? state.Inbox.Keys.Order(StringComparer.Ordinal).ToList()
            : state.Log.Where(e => e.Sequence > since).Select(e => e.Id).Distinct().Order(StringComparer.Ordinal).ToList();
        var page = entries.Skip(offset).Take(InboxPageSize).ToList();
        var upserts = page.Where(state.Inbox.ContainsKey).Select(id => state.Inbox[id]).ToList();
        var removed = page.Where(id => !state.Inbox.ContainsKey(id)).ToList();
        var more = offset + page.Count < entries.Count;
        var next = more
            ? $"page:{state.Epoch}:{since}:{offset + page.Count}:{(full ? "full" : "delta")}"
            : $"fake:{state.Epoch}:{state.Sequence}";
        return new InboxChanges(upserts, removed, next, more, full);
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
            throw new AccountProviderException(failure);
        }
        return mailbox;
    }

    private sealed record AuthCode(EmailMailbox Mailbox, string Challenge, string? Scope);
    private sealed record Mailbox(ProviderAccount Profile, List<EmailMessage> Messages)
    {
        public AccountProviderFailure? Failure { get; set; }
        public ProviderCalendar[] Calendars { get; set; } = [];
        public AccountProviderFailure? CalendarFailure { get; set; }
        public Dictionary<string, InboxMessage> Inbox { get; } = new(StringComparer.Ordinal);
        public List<(long Sequence, string Id)> Log { get; } = [];
        public long Sequence { get; set; }
        public int Epoch { get; set; }
        public (int Pages, AccountProviderFailure Failure)? PendingFailure { get; set; }
    }
}

/// <summary>Sends the connect flow's code exchange and user info to the fake mailbox provider.</summary>
internal sealed class FakeAccountProvider(FakeEmailProvider provider) : IAccountProvider
{
    public AccountProviderKind Kind { get; } = new("fake", "Fake");
    public IReadOnlyList<string> SignInScopes => [];
    public IReadOnlyCollection<Type> SupportedFeatures => [];

    public Task<OAuthTokenResponse> ExchangeCodeAsync(Guid ownerId, HttpClient client, OAuthOptions options,
        OAuthCodeExchangeContext exchange, CancellationToken ct) => provider.ExchangeAsync(ownerId, client, options, exchange, ct);

    public Task<ProviderAccount?> GetUserInfoAsync(Guid ownerId, HttpClient client, string endpoint, string accessToken, CancellationToken ct) =>
        provider.GetAccountAsync(ownerId, client, endpoint, accessToken, ct);

    public void BindFeatures(AccountBinding binding, Microsoft.AspNetCore.Http.Features.IFeatureCollection features)
    {
    }
}

/// <summary>
/// A provider with <paramref name="real"/>'s kind, scopes and supported features whose accounts read their calendars from
/// <paramref name="fake"/> through the real <see cref="CalendarReadFeature"/>.
/// </summary>
internal sealed class FakeCalendarAccountProvider(IAccountProvider real, FakeEmailProvider fake) : IAccountProvider
{
    public AccountProviderKind Kind => real.Kind;
    public IReadOnlyList<string> SignInScopes => real.SignInScopes;
    public IReadOnlyCollection<Type> SupportedFeatures => real.SupportedFeatures;

    public Task<OAuthTokenResponse> ExchangeCodeAsync(Guid ownerId, HttpClient client, OAuthOptions options,
        OAuthCodeExchangeContext exchange, CancellationToken ct) => real.ExchangeCodeAsync(ownerId, client, options, exchange, ct);

    public Task<ProviderAccount?> GetUserInfoAsync(Guid ownerId, HttpClient client, string endpoint, string accessToken, CancellationToken ct) =>
        real.GetUserInfoAsync(ownerId, client, endpoint, accessToken, ct);

    public void BindFeatures(AccountBinding binding, IFeatureCollection features)
    {
        if (binding.Allows(ConnectedAccountCapabilities.Calendar))
        {
            features.Set<ICalendarReadFeature>(new CalendarReadFeature(binding,
                (grant, from, until, ct) => fake.ReadCalendarsAsync(binding.Mailbox, grant, from, until, ct)));
        }
    }
}
