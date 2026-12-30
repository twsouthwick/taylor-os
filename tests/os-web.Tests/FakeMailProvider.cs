using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

/// <summary>One owner's synthetic provider account in <see cref="FakeMailProvider"/>.</summary>
internal sealed record ProviderAccountKey(Guid OwnerId, string ProviderAccountId)
{
    /// <summary>The bound account's key, for the user whose scope bound it.</summary>
    public static ProviderAccountKey For(IAccountFeatureContext context)
    {
        var grant = ((AccountFeatureContext)context).Grant;
        var row = Assert.IsAssignableFrom<ProviderAccountRow>(grant.ProviderRow);
        return new(row.OwnerId, grant.ProviderAccountId);
    }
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
    private readonly Dictionary<string, AuthCode> _codes = [];
    private readonly Dictionary<string, ProviderAccountKey> _grants = [];

    public int ExchangeAttempts { get; private set; }
    public List<(ProviderAccountKey Mailbox, string MessageId, string Destination)> AttemptedWrites { get; } = [];
    public List<(string MessageId, string FolderId, string Destination)> FolderMoveRequests { get; } = [];
    public Func<string, string, string, CleanupWriteResult>? MoveFromFolder { get; set; }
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
        _codes.Add(code, new AuthCode(mailbox, challenge, scope));

    public void SetFailure(ProviderAccountKey mailbox, AccountProviderFailure? failure) => _mailboxes[mailbox].Failure = failure;

    public void SeedCalendars(ProviderAccountKey mailbox, params ProviderCalendar[] calendars) => _mailboxes[mailbox].Calendars = calendars;

    public void SetCalendarFailure(ProviderAccountKey mailbox, AccountProviderFailure? failure) => _mailboxes[mailbox].CalendarFailure = failure;

    public Task<ProviderCalendar[]> ReadCalendarsAsync(ProviderAccountKey mailbox, string accessToken,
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

    /// <summary>
    /// The provider's token and user info endpoints, for the host's OAuth backchannel. The code exchange checks the PKCE
    /// verifier and client secret, and only the user info request carries the access token.
    /// </summary>
    public HttpMessageHandler OAuthEndpoints => new Endpoints(this);

    private async Task<HttpResponseMessage> ExchangeAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ExchangeAttempts++;
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Null(request.Headers.Authorization);
        var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct));
        Assert.Equal("authorization_code", form["grant_type"].ToString());
        Assert.Equal("synthetic", form["client_secret"].ToString());
        Assert.EndsWith("/callback", form["redirect_uri"].ToString(), StringComparison.Ordinal);
        if (!_codes.Remove(form["code"].ToString(), out var code)
            || form[OAuthConstants.CodeVerifierKey].ToString() is not { Length: > 0 } verifier
            || WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))) != code.Challenge)
        {
            return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":"invalid_grant"}""") };
        }

        GetMailbox(code.Mailbox);
        var token = $"synthetic-access-{form["code"]}";
        _grants.Add(token, code.Mailbox);
        var values = new Dictionary<string, object>
        {
            ["access_token"] = token, ["refresh_token"] = $"synthetic-refresh-{form["code"]}",
            ["token_type"] = "Bearer", ["expires_in"] = 3600
        };
        if (code.Scope is not null)
        {
            values.Add("scope", code.Scope);
        }
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(values)) };
    }

    private HttpResponseMessage GetUserInfo(HttpRequestMessage request)
    {
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        if (!_grants.TryGetValue(request.Headers.Authorization?.Parameter ?? "", out var mailbox))
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
        var profile = GetMailbox(mailbox).Profile;
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { sub = profile.Id, email = profile.DisplayName }))
        };
    }

    private sealed class Endpoints(FakeMailProvider provider) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal)
                    ? await provider.ExchangeAsync(request, ct)
                    : provider.GetUserInfo(request);
            }
            catch (AccountProviderException ex)
            {
                return new HttpResponseMessage(ex.Failure switch
                {
                    AccountProviderFailure.ReconnectRequired => HttpStatusCode.Unauthorized,
                    AccountProviderFailure.Throttled => HttpStatusCode.TooManyRequests,
                    _ => HttpStatusCode.ServiceUnavailable
                });
            }
        }
    }

    public Task<IReadOnlyList<EmailMessage>> ListMessagesAsync(ProviderAccountKey mailbox, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<EmailMessage>>(GetMailbox(mailbox).Messages.ToArray());
    }

    /// <summary>
    /// Binds Inbox reads and moves for <paramref name="context"/>'s account through the real
    /// features, so the account's token source and the move authorization run as they do for a hosted provider.
    /// </summary>
    public void BindMailFeatures(IAccountFeatureContext context)
    {
        var features = context.Host.Features;
        var account = ProviderAccountKey.For(context);
        if (context.Access.Contains(MailAccountAccess.Read))
        {
            features.Set<IInboxChangesFeature>(new Inbox(context, this, account));
        }
        if (BindsMoves && context.Access.Contains(MailAccountAccess.Write))
        {
            features.Set<IMailMoveFeature>(new MailMoveFeature(context, new Writer(this, account)));
        }
        if (Conversations?.Invoke(context) is { } conversations)
        {
            features.Set(conversations);
        }
        if (RawMessages?.Invoke(context) is { } raw)
        {
            features.Set(raw);
        }
        if (context.Access.Contains(MailAccountAccess.Read) && MessageBodies?.Invoke(context) is { } bodies)
        {
            features.Set(bodies);
        }
        if (context.Access.Contains(MailAccountAccess.Read) && Folders?.Invoke(context) is { } folders)
        {
            features.Set(folders);
        }
    }

    /// <summary>Whether mail accounts get a move feature. The mail module still removes it unless cleanup is enabled.</summary>
    public bool BindsMoves { get; set; } = true;

    /// <summary>Runs after the move of a message was authorized and before the provider write.</summary>
    public Func<string, CancellationToken, Task>? BeforeMove { get; set; }

    /// <summary>Results to report instead of moving a message, by message id. The attempt is still recorded.</summary>
    public Dictionary<string, CleanupWriteResult> MoveResults { get; } = [];

    /// <summary>Binds each account's conversation reads, for automatic triage.</summary>
    public Func<IAccountFeatureContext, IConversationFeature?>? Conversations { get; set; }

    /// <summary>Binds each account's raw message reads, for unsubscribe checks.</summary>
    public Func<IAccountFeatureContext, IRawMessageFeature?>? RawMessages { get; set; }

    /// <summary>Binds each account's message body reads, for the saved message text.</summary>
    public Func<IAccountFeatureContext, IMessageBodyFeature?>? MessageBodies { get; set; }

    /// <summary>Binds each account's folder tree and folder reads, for folder sync.</summary>
    public Func<IAccountFeatureContext, IMailFoldersFeature?>? Folders { get; set; }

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
        var state = GetMailbox(mailbox);
        var index = state.Messages.FindIndex(m => m.Id == messageId);
        if (index >= 0)
        {
            state.Messages[index] = state.Messages[index] with { Folder = destinationFolder };
        }
        else if (state.Inbox.Remove(messageId))
        {
            // A delivered Inbox message leaves the Inbox, as a change the next sync reads.
            state.Log.Add((++state.Sequence, messageId));
        }
        else
        {
            throw new InvalidOperationException("The synthetic message does not exist.");
        }
        return Task.CompletedTask;
    }

    private sealed class Inbox(IAccountFeatureContext context, FakeMailProvider provider, ProviderAccountKey account) : IInboxChangesFeature
    {
        public Task<InboxChanges> ReadChangesAsync(string? cursor, bool entireInbox, CancellationToken ct) =>
            context.Tokens.ReadWithRetryAsync(token => provider.ReadInboxChangesAsync(account, new(token, cursor, entireInbox), ct), ct);
    }

    private sealed class Writer(FakeMailProvider provider, ProviderAccountKey account) : IMailboxCleanupWriter
    {
        public async Task<CleanupWriteResult?> MoveAsync(HttpClient client, string accessToken, string messageId, string? sourceFolderId,
            string destinationId, Func<CancellationToken, Task<bool>> reauthorize, CancellationToken ct)
        {
            if (provider.BeforeMove is { } beforeMove)
            {
                await beforeMove(messageId, ct);
            }
            if (sourceFolderId is not null)
            {
                if (!await reauthorize(ct)) return null;
                provider.FolderMoveRequests.Add((messageId, sourceFolderId, destinationId));
                return (provider.MoveFromFolder ?? throw new InvalidOperationException("Configure the synthetic folder writer."))
                    (messageId, sourceFolderId, destinationId);
            }
            if (provider.MoveResults.TryGetValue(messageId, out var result))
            {
                provider.AttemptedWrites.Add((account, messageId, destinationId));
                return result;
            }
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

/// <summary>Binds the fake mailbox provider's accounts. The host runs the connect flow against <see cref="FakeMailProvider.OAuthEndpoints"/>.</summary>
internal sealed class FakeAccountProvider(FakeMailProvider provider, AccountProviderKind? kind = null)
    : IAccountProvider, IFeatureProvider<IAccountFeatureContext>
{
    public AccountProviderKind Kind { get; } = kind ?? new("fake", "Fake");

    internal static AccountProviderMetadata MetadataFor(string providerId) => new(new FeatureCollection
    {
        [typeof(MailThreadSource)] = new MailThreadSource(providerId switch
        {
            ConnectedAccountProviders.Google => new MessageSourceKind("Gmail"),
            ConnectedAccountProviders.Graph => new MessageSourceKind("Outlook"),
            _ => new("Synthetic mail"),
        }),
        [typeof(MailCleanupFeature)] = providerId switch
        {
            ConnectedAccountProviders.Google => new MailCleanupFeature(
                new(GmailCleanupDestination.Archive, "Archive (remove Inbox label)", MailCleanupCacheEffect.RemoveSourceAndKeepOtherMemberships, "Remove label"),
                new(GmailCleanupDestination.Trash, "Move to Trash", MailCleanupCacheEffect.RemoveAll), ExcludedFolderId: "SENT"),
            ConnectedAccountProviders.Graph => new MailCleanupFeature(
                new(OutlookCleanupDestination.Archive, "Move to Archive", MailCleanupCacheEffect.RemoveSource),
                new(OutlookCleanupDestination.DeletedItems, "Move to Deleted Items", MailCleanupCacheEffect.RemoveSource)),
            _ => new MailCleanupFeature(
                new("file-away", "File away", MailCleanupCacheEffect.RemoveSource),
                new("recoverable-bin", "Move to recoverable bin", MailCleanupCacheEffect.RemoveAll)),
        },
    });

    public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        provider.BindMailFeatures(context);
        return next();
    }
}

/// <summary>
/// A provider with <paramref name="kind"/> whose accounts read their calendars from <paramref name="fake"/> with the bound
/// token source. With <paramref name="writes"/>, accounts the grant allows also get a calendar write feature that is never
/// called.
/// </summary>
internal sealed class FakeCalendarAccountProvider(AccountProviderKind kind, FakeMailProvider fake, bool writes = false)
    : IAccountProvider, IFeatureProvider<IAccountFeatureContext>
{
    public AccountProviderKind Kind => kind;

    public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        context.Bind<ICalendarReadFeature>(() => new Reader(context, fake, ProviderAccountKey.For(context)));
        if (writes)
        {
            context.Bind(() => Substitute.For<ICalendarWriteFeature>());
        }
        return next();
    }

    private sealed class Reader(IAccountFeatureContext context, FakeMailProvider fake, ProviderAccountKey account) : ICalendarReadFeature
    {
        public Task<ProviderCalendar[]> ReadCalendarsAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken ct) =>
            new CalendarTokenSource(context.Tokens).ReadWithRetryAsync(token =>
                fake.ReadCalendarsAsync(account, token, from, until, ct), ct);
    }
}

internal static class TestAccountResolver
{
    /// <summary>Binds Google grants for the Accounts pane without binding any provider features.</summary>
    public static async Task<IConnectedAccount[]> BindAllAsync(IProviderAccountStore accounts)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.TayOs.AddAccountFeatures().AddAccountBindingClients();
        var services = builder.Services.AddOptions().AddSingleton<ConnectedAccountScopes>().AddSingleton(TimeProvider.System);
        services.AddSingleton<IDataProtectionProvider, EphemeralDataProtectionProvider>();
        var settings = TestAccountProviders.Settings();
        var kind = settings.Kind(ConnectedAccountProviders.Google)!;
        builder.TayOs.AddTestAccessAreas()
            .AddAccountScopes(kind.Id, CalendarAccountAccess.ReadId, ["calendar.read"], typeof(ICalendarReadFeature));
        services.AddSingleton(new AccountProviderDefinition(kind, _ => AccountProviderConfiguration.NotConfigured(kind)));
        services.AddKeyedSingleton<IAccountProvider>(kind.Id, new TestAccountProvider(kind));
        var user = TestAccountStores.User(Guid.NewGuid(), new Dictionary<string, IProviderAccountStore> { [kind.Id] = accounts });
        await using var built = services.BuildServiceProvider();
        var http = Substitute.For<IHttpClientFactory>();
        http.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient());
        var clients = new AccountBindingClients(settings, Substitute.For<IDelegatedTokenRefresher>(), http,
            built.GetRequiredService<CredentialAccountHttp>(), TimeProvider.System, NullLogger<ConnectedAccountResolver>.Instance,
            built.GetRequiredService<CredentialAccessTokens>());
        var binder = new ConnectedAccountResolver(built.GetServices<AccountProviderDefinition>(),
            built.GetRequiredService<ConnectedAccountScopes>(), clients, built,
            built.GetRequiredService<IFeatureChain<IAccountFeatureContext>>(), TimeProvider.System);
        List<IConnectedAccount> bound = [];
        foreach (var grant in await accounts.LoadAllAsync(default))
            bound.Add(await binder.BindAsync(user, grant, Microsoft.Extensions.FileProviders.NullChangeToken.Singleton, default)
                ?? throw new InvalidOperationException("Test account provider is unavailable."));
        return [.. bound];
    }

    private sealed class TestAccountProvider(AccountProviderKind kind) : IAccountProvider
    {
        public AccountProviderKind Kind => kind;
    }
}
