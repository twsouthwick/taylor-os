using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests.Infrastructure;

/// <summary>
/// A migrated PostgreSQL database with two synthetic owners and the real Inbox, embedding, connected-account and job
/// stores. Writes run under a real job lease and the connection's current grant.
/// </summary>
internal sealed class InboxDataTest(PostgresTestDatabase database) : IAsyncDisposable
{
    internal static readonly DateTimeOffset Received = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private readonly ProtectedCache _cache = new(new EphemeralDataProtectionProvider());
    private readonly IDataProtectionProvider _tokens = new EphemeralDataProtectionProvider();
    private readonly JobSignals _signals = new();
    private readonly OwnerChanges _changes = new(TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<OwnerChanges>.Instance);
    private IDbContextFactory<TayOsDbContext>? _factory;

    public Guid OwnerId { get; private set; }
    public Guid OtherOwnerId { get; private set; }
    public FaultInterceptor Faults { get; } = new();
    public IDbContextFactory<TayOsDbContext> Factory => _factory ??= database.CreateContextFactory(Faults);
    public OwnerContexts Scoped => new(Factory);
    public IUserDbContextFactory ContextsFor(Guid ownerId) => new UserDbContextFactory(new TestCurrentUser(ownerId), Scoped.Factory);
    public InboxStore Inbox => InboxFor(OwnerId);
    public InboxStore InboxFor(Guid ownerId) => new(ContextsFor(ownerId), TimeProvider.System, _cache, _changes, new TestCurrentUser(ownerId));
    public MessageEmbeddingStore Embeddings => EmbeddingsFor(OwnerId);
    public MessageEmbeddingStore EmbeddingsFor(Guid ownerId) => new(ContextsFor(ownerId), _cache);
    public MessageDigestStore Digests => DigestsFor(OwnerId);
    public MessageDigestStore DigestsFor(Guid ownerId) => new(ContextsFor(ownerId), _cache);
    public InboxBriefingStore Briefings => BriefingsFor(OwnerId);
    public InboxBriefingStore BriefingsFor(Guid ownerId) => new(ContextsFor(ownerId), _cache, TimeProvider.System);
    public CleanupPlanStore BriefingCleanup => new(ContextsFor(OwnerId), TimeProvider.System, _cache);
    public ConnectedAccountStore Accounts(Guid owner) => new(ContextsFor(owner), new TestCurrentUser(owner), _tokens, TimeProvider.System, _changes);
    private static IOptions<JobRunnerOptions> QueueOptions => Options.Create(new JobRunnerOptions { MaxConcurrency = 8 });
    public PostgresJobQueue Queue => QueueFor(OwnerId);
    public PostgresJobQueue QueueFor(Guid ownerId)
    {
        var user = new TestCurrentUser(ownerId);
        return new(new UserDbContextFactory(user, Scoped.Factory), user, _signals, _cache, _changes,
            registrations: TestJobRegistrations.Platform);
    }
    public PostgresJobSystemStore SystemJobs => new(Factory, QueueOptions, _changes, _signals, _cache);

    public static InboxMessage Message(string id, string subject, bool isRead = false) =>
        new(id, $"Sender {id} <{id}@example.test>", subject, Received.AddMinutes(id[0]), isRead, $"Preview of {subject}");

    public static async Task<InboxDataTest> CreateAsync(PostgresFixture postgres)
    {
        var test = new InboxDataTest(await postgres.CreateAppMigratedAsync());
        try
        {
            var users = new AppUserStore(test.Factory, TimeProvider.System);
            test.OwnerId = await users.ResolveAsync("https://login.example.test", "alice", null, default);
            test.OtherOwnerId = await users.ResolveAsync("https://login.example.test", "bob", null, default);
            return test;
        }
        catch
        {
            await test.DisposeAsync();
            throw;
        }
    }

    public async Task<string> ConnectAsync(Guid ownerId, string provider, string subject)
    {
        Assert.Equal("connected", await Accounts(ownerId).SaveAsync(provider, null, new ProviderAccount(subject, $"{subject}@example.test"),
            Tokens("synthetic-access"), default));
        return (await Accounts(ownerId).ListAsync(default)).Single(a => a.Provider == provider && a.DisplayName == $"{subject}@example.test").Id;
    }

    public async Task ReconnectAsync(Guid ownerId, string alias, string provider, string subject)
    {
        var revision = (await Accounts(ownerId).GetGrantAsync(alias, default))!.Revision;
        Assert.Equal("reconnected", await Accounts(ownerId).SaveAsync(provider, new ReconnectTarget(alias, revision),
            new ProviderAccount(subject, $"{subject}@example.test"), Tokens("new-access"), default));
    }

    private static DelegatedTokens Tokens(string access) =>
        new(access, "synthetic-refresh", DateTimeOffset.UtcNow.AddHours(1), "synthetic-client");

    /// <summary>Queues and claims a real sync job, returning its lease.</summary>
    public async Task<(JobSnapshot Job, JobLease Lease)> ClaimAsync(Guid ownerId, string alias)
    {
        var queued = await QueueFor(ownerId).EnqueueAsync(new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail", "Sync",
            Kind: MailJobKinds.SyncInbox, ConnectionAlias: alias), replaySafe: true, default);
        var claimed = Assert.IsType<JobSnapshot>(await SystemJobs.ClaimAsync(default));
        Assert.Equal(queued.Id, claimed.Id);
        return (claimed, new JobLease(ownerId, claimed.Id, claimed.LeaseToken));
    }

    public async Task<InboxWriteFence> FenceAsync(Guid ownerId, string alias, JobLease lease) =>
        new((await Accounts(ownerId).GetGrantAsync(alias, default))!.Revision, lease);

    /// <summary>Runs <paramref name="write"/> under a claimed job's lease, then completes the job.</summary>
    public async Task<T> WithLeaseAsync<T>(Guid ownerId, string alias, Func<InboxWriteFence, JobLease, Task<T>> write)
    {
        var (job, lease) = await ClaimAsync(ownerId, alias);
        try
        {
            return await write(await FenceAsync(ownerId, alias, lease), lease);
        }
        finally
        {
            await SystemJobs.FinishAsync(job, WorkItemStatus.Completed, "Done.", null, null, TimeSpan.Zero, default);
        }
    }

    public Task<InboxApplyResult> ApplyAsync(Guid ownerId, string alias, InboxSyncBatch batch) =>
        WithLeaseAsync(ownerId, alias, (fence, _) => InboxFor(ownerId).ApplyAsync(alias, batch, fence, default));

    public async Task SeedAsync(Guid ownerId, string alias, params InboxMessage[] messages) =>
        Assert.Equal(InboxWriteResult.Saved, (await ApplyAsync(ownerId, alias, new InboxSyncBatch(messages, [], true, "cursor", false))).Result);

    public async Task ClassifyAsync(Guid ownerId, string alias, params (string Id, MailCategory Category, MailSuggestion Suggestion)[] results)
    {
        var inbox = InboxFor(ownerId);
        var read = await inbox.ReadMessagesAsync(alias, 50, default);
        await inbox.SaveAsync(alias, results.Select(result =>
        {
            var message = read.Single(m => m.Id.EndsWith(":" + result.Id, StringComparison.Ordinal));
            return new MailClassification(message.Id, message.Subject, result.Category, "Reason.", result.Suggestion);
        }).ToList(), default);
    }

    public async Task<InboxSyncState> ReadStateAsync(Guid ownerId, string alias)
    {
        await using var db = await Scoped.CreateDbContextAsync(ownerId);
        return await db.InboxSyncStates.AsNoTracking().SingleAsync(s => s.MailboxAlias == alias);
    }

    public ValueTask DisposeAsync() => database.DisposeAsync();
}
