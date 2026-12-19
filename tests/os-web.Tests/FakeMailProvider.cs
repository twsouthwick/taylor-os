using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TayOs.Services;

namespace TayOs.Tests;

/// <summary>One owner's synthetic provider account in <see cref="FakeMailProvider"/>.</summary>
internal sealed record ProviderAccountKey(Guid OwnerId, string ProviderAccountId)
{
    public static ProviderAccountKey For(AccountBinding binding) => new(binding.OwnerId, binding.Grant.ProviderAccountId);
}

// From and Body are untrusted synthetic text, read only by owner-scoped jobs such as Copilot mail work (#79).
internal sealed record EmailMessage(string Id, string Subject, string Folder, string From = "", string Body = "");

/// <summary>
/// Synthetic mail and calendar accounts. Connected accounts reach it through the same features the hosted providers bind:
/// see <see cref="FakeAccountProvider"/> and <see cref="BindMailFeatures"/>.
/// </summary>
internal sealed class FakeMailProvider
{
    private readonly Dictionary<ProviderAccountKey, Mailbox> _mailboxes = [];
    private readonly Dictionary<(Guid OwnerId, string Code), AuthCode> _codes = [];
    private readonly Dictionary<(Guid OwnerId, string Token), ProviderAccountKey> _grants = [];

    public int ExchangeAttempts { get; private set; }
    public List<(ProviderAccountKey Mailbox, string MessageId, string Destination)> AttemptedWrites { get; } = [];
    public List<(ProviderAccountKey Mailbox, string? Cursor, string AccessToken)> InboxReads { get; } = [];
    public int InboxPageSize { get; set; } = 50;

    /// <summary>Access tokens the fake rejects as expired, like a provider's 401.</summary>
    public HashSet<string> RejectedAccessTokens { get; } = new(StringComparer.Ordinal);

    /// <summary>Runs before each Inbox read so a test can act while a sync is in progress.</summary>
    public Func<InboxReadRequest, CancellationToken, Task>? BeforeInboxRead { get; set; }

    public ProviderAccountKey Seed(Guid owner, string subject, string displayName, params EmailMessage[] messages)
    {
        var mailbox = new ProviderAccountKey(owner, subject);
        _mailboxes.Add(mailbox, new Mailbox(new ProviderAccount(subject, displayName), messages.ToList()));
        return mailbox;
    }

    public void Authorize(string code, ProviderAccountKey mailbox, string challenge, string? scope = null) =>
        _codes.Add((mailbox.OwnerId, code), new AuthCode(mailbox, challenge, scope));

    public void SetFailure(ProviderAccountKey mailbox, AccountProviderFailure? failure) => _mailboxes[mailbox].Failure = failure;

    public void SeedCalendars(ProviderAccountKey mailbox, params ProviderCalendar[] calendars) => _mailboxes[mailbox].Calendars = calendars;

    public void SetCalendarFailure(ProviderAccountKey mailbox, AccountProviderFailure? failure) => _mailboxes[mailbox].CalendarFailure = failure;

    public Task<ProviderCalendar[]> ReadCalendarsAsync(ProviderAccountKey mailbox, DelegatedTokens grant,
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
    public void Deliver(ProviderAccountKey mailbox, params InboxMessage[] messages)
    {
        var state = _mailboxes[mailbox];
        foreach (var message in messages)
        {
            state.Inbox[message.Id] = message;
            state.Log.Add((++state.Sequence, message.Id));
        }
    }

    public void RemoveFromInbox(ProviderAccountKey mailbox, string id)
    {
        var state = _mailboxes[mailbox];
        state.Inbox.Remove(id);
        state.Log.Add((++state.Sequence, id));
    }

    /// <summary>Makes every saved cursor for the mailbox invalid, like an expired delta or history ID.</summary>
    public void ExpireCursors(ProviderAccountKey mailbox) => _mailboxes[mailbox].Epoch++;

    /// <summary>Lets <paramref name="pages"/> more Inbox reads succeed, then fails once with <paramref name="failure"/>.</summary>
    public void FailInboxReadAfter(ProviderAccountKey mailbox, int pages, AccountProviderFailure failure) =>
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

    public Task<IReadOnlyList<EmailMessage>> ListMessagesAsync(ProviderAccountKey mailbox, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<EmailMessage>>(GetMailbox(mailbox).Messages.ToArray());
    }

    /// <summary>
    /// Binds Inbox reads and, when cleanup is allowed, moves for <paramref name="binding"/>'s account through the real
    /// features, so the account's token source and the move authorization run as they do for a hosted provider.
    /// </summary>
    public void BindMailFeatures(AccountBinding binding, IFeatureCollection features)
    {
        var account = ProviderAccountKey.For(binding);
        if (binding.Grant.Capabilities.HasFlag(ConnectedAccountCapabilities.Mail))
        {
            features.Set<IInboxChangesFeature>(new InboxChangesFeature(binding,
                (_, request, ct) => ReadInboxChangesAsync(account, request, ct)));
        }
        if (binding.Grant.CleanupEnabled && binding.Grant.Capabilities.HasFlag(ConnectedAccountCapabilities.Mail))
        {
            features.Set<IMailMoveFeature>(new MailMoveFeature(binding, new Writer(this, account)));
        }
    }

    public async Task<InboxChanges> ReadInboxChangesAsync(ProviderAccountKey account, InboxReadRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        InboxReads.Add((account, request.Cursor, request.AccessToken));
        if (BeforeInboxRead is { } before)
        {
            await before(request, ct);
        }
        if (RejectedAccessTokens.Contains(request.AccessToken))
        {
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        }
        var state = GetMailbox(account);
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

    public Task MoveMessageAsync(ProviderAccountKey mailbox, string messageId, string destinationFolder, CancellationToken ct)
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

    private sealed class Writer(FakeMailProvider provider, ProviderAccountKey account) : IMailboxCleanupWriter
    {
        public async Task<CleanupWriteResult> MoveAsync(HttpClient client, string accessToken, string messageId, string destinationId,
            CancellationToken ct)
        {
            await provider.MoveMessageAsync(account, messageId, destinationId, ct);
            return CleanupWriteResult.Moved;
        }
    }

    private Mailbox GetMailbox(ProviderAccountKey key)
    {
        var mailbox = _mailboxes[key];
        if (mailbox.Failure is { } failure)
        {
            throw new AccountProviderException(failure);
        }
        return mailbox;
    }

    private sealed record AuthCode(ProviderAccountKey Mailbox, string Challenge, string? Scope);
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
internal sealed class FakeAccountProvider(FakeMailProvider provider) : IAccountProvider
{
    public AccountProviderKind Kind { get; } = new("fake", "Fake");
    public IReadOnlyList<string> SignInScopes => [];
    public IReadOnlyCollection<Type> SupportedFeatures => [];

    public Task<OAuthTokenResponse> ExchangeCodeAsync(Guid ownerId, HttpClient client, OAuthOptions options,
        OAuthCodeExchangeContext exchange, CancellationToken ct) => provider.ExchangeAsync(ownerId, client, options, exchange, ct);

    public Task<ProviderAccount?> GetUserInfoAsync(Guid ownerId, HttpClient client, string endpoint, string accessToken, CancellationToken ct) =>
        provider.GetAccountAsync(ownerId, client, endpoint, accessToken, ct);

    public void BindFeatures(AccountBinding binding, IFeatureCollection features) => provider.BindMailFeatures(binding, features);
}

/// <summary>
/// A provider with <paramref name="real"/>'s kind, scopes and supported features whose accounts read their calendars from
/// <paramref name="fake"/> through the real <see cref="CalendarReadFeature"/>.
/// </summary>
internal sealed class FakeCalendarAccountProvider(IAccountProvider real, FakeMailProvider fake) : IAccountProvider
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
                (grant, from, until, ct) => fake.ReadCalendarsAsync(ProviderAccountKey.For(binding), grant, from, until, ct)));
        }
    }
}

/// <summary>An account provider whose accounts get the features <paramref name="bind"/> sets.</summary>
internal sealed class TestAccountProvider(Action<AccountBinding, IFeatureCollection> bind) : IAccountProvider
{
    public AccountProviderKind Kind { get; } = new("test", "Test");
    public IReadOnlyList<string> SignInScopes => [];
    public IReadOnlyCollection<Type> SupportedFeatures => [];

    public Task<OAuthTokenResponse> ExchangeCodeAsync(Guid ownerId, HttpClient client, OAuthOptions options,
        OAuthCodeExchangeContext exchange, CancellationToken ct) => throw new NotSupportedException();

    public Task<ProviderAccount?> GetUserInfoAsync(Guid ownerId, HttpClient client, string endpoint, string accessToken, CancellationToken ct) =>
        throw new NotSupportedException();

    public void BindFeatures(AccountBinding binding, IFeatureCollection features) => bind(binding, features);
}

internal static class TestAccountResolver
{
    /// <summary>
    /// A real resolver whose Graph and Google accounts get the features <paramref name="bind"/> sets, with the real token
    /// source. Tokens can't be refreshed, so a test that needs a refresh fails.
    /// </summary>
    public static ConnectedAccountResolver Create(IConnectedAccountStore accounts, Action<AccountBinding, IFeatureCollection> bind)
    {
        var services = new ServiceCollection().AddOptions().AddSingleton<ConnectedAccountScopes>();
        foreach (var provider in new[] { ConnectedAccountProviders.Graph, ConnectedAccountProviders.Google })
        {
            services.AddKeyedSingleton<IAccountProvider>(provider, new TestAccountProvider(bind));
        }
        var built = services.BuildServiceProvider();
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient());
        return new ConnectedAccountResolver(accounts, new ConnectedAccountSettings(_ => null), built.GetRequiredService<ConnectedAccountScopes>(),
            Substitute.For<IDelegatedTokenRefresher>(), http, built, TimeProvider.System, Substitute.For<IOwnerChanges>(),
            NullLogger<ConnectedAccountResolver>.Instance);
    }
}
