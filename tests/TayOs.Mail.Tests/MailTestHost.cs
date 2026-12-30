using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Testing.Fakes;

namespace TayOs.Mail.Tests;

internal sealed class MailTestHost : IAsyncDisposable
{
    public const string Alias = "work";
    public static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private readonly TayOsTestHost _host = new();
    private readonly InMemoryConnectedAccountState _state = new();
    private readonly InMemoryAccountGrants _grants = new();
    private readonly Guid _owner = Guid.NewGuid();
    private TayOsTestHost.OpenedUser _user = null!;

    public Guid Revision { get; } = Guid.NewGuid();
    public InMemoryInboxStore Inbox { get; }
    public InMemoryMailFolderStore Folders { get; }
    public InboxWriteFence Fence => new(Revision, _owner, Guid.NewGuid(), Guid.NewGuid());
    public IUserMail Mail => _user.Mail;
    public InMemoryJobQueue Queue { get; } = new(TimeProvider.System);
    public Guid Consent { get; } = Guid.NewGuid();
    public InMemoryInboxTriageRunStore Triage { get; }
    public InMemoryInboxTriageScheduleStore DueTriage { get; } = new();
    public Guid OwnerId => _owner;
    public IReadOnlyList<(Guid Owner, ChangeTopic Topic)> Published => _host.Changes.Published;
    public InMemoryCleanupPlans Cleanup { get; }
    public InMemoryCleanupInstructions Instructions { get; }
    public InMemoryCleanupAgentMail AgentMail { get; } = new();
    public InMemoryMessageDigests Digests { get; } = new();
    public InMemoryMessageEmbeddings Embeddings { get; } = new();
    public InMemoryMessageBodies Bodies { get; } = new();

    /// <summary>Every checkpoint and write receipt the last job saved, in order.</summary>
    public List<(string Message, JobResult Result, bool Receipt)> Checkpoints { get; } = [];

    /// <summary>When set, the running job's checkpoints fail as if another worker took its lease.</summary>
    public bool CheckpointLeaseLost { get; set; }
    private Action<IFeatureCollection> _seed = null!;
    private readonly TaskCompletionSource<TabWorkRequest> _queued = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes with the first request a user queued through <see cref="Queue"/>.</summary>
    public Task<TabWorkRequest> FirstQueued => _queued.Task;

    private MailTestHost(TimeProvider time)
    {
        Inbox = new(_owner);
        Folders = new(_owner);
        Triage = new(Revision, Consent);
        Cleanup = new(Revision, time);
        Instructions = new(time);
    }

    public static async Task<MailTestHost> CreateAsync(IInboxChangesFeature? inbox = null, IMailFoldersFeature? folders = null,
        IInboxBriefingSource? briefings = null, IChatClient? chat = null,
        ConnectedAccountAccess access = ConnectedAccountAccess.MailRead, bool superseded = false, bool missingGrant = false,
        bool embeddings = false, IConversationFeature? conversations = null, IMailMoveFeature? mover = null,
        IRawMessageFeature? raw = null, IOneClickUnsubscribeVerifier? verifier = null, IOneClickUnsubscribeSender? sender = null,
        TimeProvider? time = null, IEmbeddingGenerator<string, Embedding<float>>? generator = null, IMessageThreadSource? threads = null,
        IMessageBodyFeature? bodies = null)
    {
        var test = new MailTestHost(time ?? TimeProvider.System);
        try
        {
            if (time is not null)
                test._host.With(time);
            if (verifier is not null)
                test._host.With(verifier);
            if (sender is not null)
                test._host.With(sender);
            test._host.With<ICleanupPlans>(test.Cleanup).With<ICleanupPlanRuns>(test.Cleanup)
                .With<ICleanupInstructions>(test.Instructions).With<ICleanupAgentMail>(test.AgentMail);
            test._host.With<IMessageDigestStore>(test.Digests).With<IMessageEmbeddingStore>(test.Embeddings)
                .With<IMessageBodyStore>(test.Bodies);
            test._host.With<IInboxStore>(test.Inbox).With<IMailFolderStore>(test.Folders)
                .With<IInboxTriageRunStore>(test.Triage)
                .With<IInboxTriageScheduleStore>(test.DueTriage)
                .With<IOwnerScopeFactory>(new Scopes(test))
                .With<IConnectedAccountState>(test._state)
                .With<IUserData>(new UserData(test._owner))
                .With<IDataProtectionProvider>(new EphemeralDataProtectionProvider())
                .With<IJobStateStore>(Substitute.For<IJobStateStore>())
                .With<ITransientFailureDetector>(Substitute.For<ITransientFailureDetector>())
                .With<IForeignKeyViolationDetector>(Substitute.For<IForeignKeyViolationDetector>());
            if (briefings is not null)
                test._host.With(briefings);
            if (chat is not null)
                test._host.With(chat);
            if (embeddings && generator is null)
            {
                generator = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
                generator.GetService(typeof(EmbeddingGeneratorMetadata)).Returns(new EmbeddingGeneratorMetadata("fake", null, "mail-fixture"));
            }
            if (generator is not null)
                test._host.With(generator);
            if (threads is not null)
                test._host.With(new ThreadsOverride(threads));
            test._host.Configure(builder =>
            {
                var metadata = new FeatureCollection();
                metadata.Set(new MailThreadSource(new("Fake mail")));
                builder.Builder.Services.AddKeyedSingleton("fake", new AccountProviderMetadata(metadata));
                builder.AddMail();
                builder.AddFeatureProvider<IUserFeatureContext, ThreadsLink>(order: 10);
            });
            if (!missingGrant)
                test._state.Set(new()
                {
                    OwnerId = test._owner, Alias = Alias, DisplayName = "Work mailbox", Provider = "fake",
                    Revision = test.Revision, Access = access
                });
            var account = Substitute.For<IConnectedAccount>();
            var features = new FeatureCollection();
            features.Set(inbox);
            features.Set(folders);
            features.Set(conversations);
            features.Set(mover);
            features.Set(raw);
            features.Set(bodies);
            account.Alias.Returns(Alias);
            account.Features.Returns(features);
            test._grants.Set(Alias, superseded ? Guid.NewGuid() : test.Revision, account);
            var jobs = Substitute.For<IAgentOrchestratorService>();
            jobs.QueueAsync(Arg.Any<TabWorkRequest>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                var progress = await test.Queue.EnqueueAsync(call.Arg<TabWorkRequest>(), replaySafe: true, call.Arg<CancellationToken>());
                test._queued.TrySetResult(call.Arg<TabWorkRequest>());
                return progress;
            });
            test._seed = userFeatures =>
            {
                userFeatures.Set<IUserAccountGrants>(test._grants);
                userFeatures.SetKeyed<IConnectedAccount>(Alias, account);
                userFeatures.Set(chat);
                userFeatures.Set(jobs);
                userFeatures.Set(generator);
            };
            test._user = await test._host.OpenUserAsync(test._owner, test._seed);
            return test;
        }
        catch
        {
            await test.DisposeAsync();
            throw;
        }
    }

    public Task<JobOutcome> RunAsync(JobKind kind, CancellationToken ct = default) =>
        RunAsync(kind, JsonSerializer.Serialize(new DashboardJobPayload("mail", "Mail test", null)), ct);

    /// <summary>Runs one automatic triage batch under the test's consent.</summary>
    public Task<JobOutcome> TriageAsync(CancellationToken ct = default) => RunAsync(MailJobKinds.TriageInbox,
        JsonSerializer.Serialize(new JobPayload<Guid>("mail", "Automatic Inbox triage", null, Consent)), ct);

    /// <summary>Runs one attempt of a job with the given id, as the worker would after claiming it.</summary>
    public Task<JobOutcome> RunAsync<TPayload>(JobKind kind, TPayload payload, Guid jobId, CancellationToken ct = default) =>
        RunAsync(kind, JsonSerializer.Serialize(payload), ct, jobId);

    private Task<JobOutcome> RunAsync(JobKind kind, string payload, CancellationToken ct, Guid? jobId = null)
    {
        Checkpoints.Clear();
        var job = _user.Services.GetServices<JobRegistration>().Single(registration => registration.Kind == kind);
        return job.RunAsync(_user.Services, payload, new Attempt(this, kind, jobId ?? Guid.NewGuid()), ct);
    }

    /// <summary>The module's hosted services, which the test host never starts on its own.</summary>
    public IEnumerable<IHostedService> HostedServices => _user.Services.GetServices<IHostedService>();

    public async Task<long> CacheGenerationAsync()
    {
        await using var context = await _user.Data.CreateDbContextAsync(default);
        return await _state.Query(context).Select(state => state.CacheGeneration).SingleAsync();
    }

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    public static InboxMessage Message(string id) => new(id, "sender@example.test", $"Message {id}", Now, false, "Preview");

    private sealed record ThreadsOverride(IMessageThreadSource Threads);

    // Replaces the user's thread source after the Mail owner link, as a decorator link would.
    private sealed class ThreadsLink : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            if (context.Services.GetService<ThreadsOverride>() is { } threads && context.Host.Features.Get<IUserMail>() is { } mail)
                context.Host.Features.Set<IUserMail>(new ThreadsMail(mail, threads.Threads));
            return next();
        }
    }

    private sealed class ThreadsMail(IUserMail inner, IMessageThreadSource threads) : IUserMail
    {
        public IMailInbox Inbox => inner.Inbox;
        public IMailContentSource Content => inner.Content;
        public IMailClassificationStore Classifications => inner.Classifications;
        public IMessageThreadSource Threads => threads;
        public IInboxBriefings Briefings => inner.Briefings;
        public ISavedTodayInbox SavedToday => inner.SavedToday;
        public IInboxTriage Triage => inner.Triage;
        public IMailFolderSelection FolderSelection => inner.FolderSelection;
        public IMailFolderBrowsing Folders => inner.Folders;
        public ICleanupPlans CleanupPlans => inner.CleanupPlans;
        public ICleanupInstructions CleanupInstructions => inner.CleanupInstructions;
        public IMailboxOperationStore Operations => inner.Operations;
        public IMailboxSelectionStore Selection => inner.Selection;
        public IMessageSimilarity Similarity => inner.Similarity;
        public IMessageDigests Digests => inner.Digests;
    }

    // Opens the test's owner again with the same features, as the worker and schedulers do for each owner.
    private sealed class Scopes(MailTestHost test) : IOwnerScopeFactory
    {
        public ValueTask<AsyncServiceScope> CreateSystemScopeAsync() =>
            ValueTask.FromResult(test._user.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope());

        public async ValueTask<IOpenTayOsUser> OpenUserAsync(Guid ownerId, CancellationToken ct = default) =>
            ownerId == test._owner ? await test._host.OpenUserAsync(ownerId, test._seed, ct)
                : throw new OwnerMissingException();
    }

    private sealed class Attempt(MailTestHost test, JobKind kind, Guid jobId)
        : JobContext(new(jobId, Guid.NewGuid(), kind, 1, Alias, new(test._user.Id, jobId, Guid.NewGuid())),
            test._user, JobConnection.Required, 0, 0, null)
    {
        public override JobResult? PartialResult => null;

        protected override Task<bool> SaveCheckpointAsync(int checkpoint, int progress, string message, JobResult partialResult,
            CancellationToken cancellationToken) => Save(message, partialResult, receipt: false);

        protected override Task<bool> SaveWriteReceiptAsync(int checkpoint, int progress, string message, JobResult partialResult,
            CancellationToken cancellationToken) => Save(message, partialResult, receipt: true);

        private Task<bool> Save(string message, JobResult result, bool receipt)
        {
            if (test.CheckpointLeaseLost)
                return Task.FromResult(false);
            test.Checkpoints.Add((message, result, receipt));
            return Task.FromResult(true);
        }
    }

    private sealed class UserData(Guid owner) : IUserData
    {
        private readonly DbContextOptions _options = new DbContextOptionsBuilder()
            .UseInMemoryDatabase($"mail-test-{owner:N}")
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        public Task<TayOsDbContextBase> CreateDbContextAsync(CancellationToken ct) =>
            Task.FromResult<TayOsDbContextBase>(new OwnerContext(_options, owner));
    }

    private sealed class OwnerContext : TayOsDbContextBase
    {
        public OwnerContext(DbContextOptions options, Guid owner) : base(options) => BindOwner(owner);

        protected override void ConfigurePlatform(ModelBuilder modelBuilder) { }

        public override Task LockOwnerAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
