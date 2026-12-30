using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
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

    private MailTestHost()
    {
        Inbox = new(_owner);
        Folders = new(_owner);
    }

    public static async Task<MailTestHost> CreateAsync(IInboxChangesFeature? inbox = null, IMailFoldersFeature? folders = null,
        IInboxBriefingSource? briefings = null, IChatClient? chat = null,
        ConnectedAccountAccess access = ConnectedAccountAccess.MailRead, bool superseded = false, bool missingGrant = false,
        bool embeddings = false)
    {
        var test = new MailTestHost();
        try
        {
            test._host.With<IInboxStore>(test.Inbox).With<IMailFolderStore>(test.Folders)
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
            if (embeddings)
            {
                var generator = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
                generator.GetService(typeof(EmbeddingGeneratorMetadata)).Returns(new EmbeddingGeneratorMetadata("fake", null, "mail-fixture"));
                test._host.With(generator);
            }
            test._host.Configure(builder =>
            {
                var metadata = new FeatureCollection();
                metadata.Set(new MailThreadSource(new("Fake mail")));
                builder.Builder.Services.AddKeyedSingleton("fake", new AccountProviderMetadata(metadata));
                builder.AddMail();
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
            account.Alias.Returns(Alias);
            account.Features.Returns(features);
            test._grants.Set(Alias, superseded ? Guid.NewGuid() : test.Revision, account);
            var jobs = Substitute.For<IAgentOrchestratorService>();
            jobs.QueueAsync(Arg.Any<TabWorkRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
                test.Queue.EnqueueAsync(call.Arg<TabWorkRequest>(), replaySafe: true, call.Arg<CancellationToken>()));
            test._user = await test._host.OpenUserAsync(test._owner, userFeatures =>
            {
                userFeatures.Set<IUserAccountGrants>(test._grants);
                userFeatures.SetKeyed<IConnectedAccount>(Alias, account);
                userFeatures.Set(chat);
                userFeatures.Set(jobs);
            });
            return test;
        }
        catch
        {
            await test.DisposeAsync();
            throw;
        }
    }

    public Task<JobOutcome> RunAsync(JobKind kind, CancellationToken ct = default)
    {
        var job = _user.Services.GetServices<JobRegistration>().Single(registration => registration.Kind == kind);
        var title = new DashboardJobPayload("mail", "Mail test", null);
        return job.RunAsync(_user.Services, JsonSerializer.Serialize(title), new Attempt(_user, kind, Guid.NewGuid()), ct);
    }

    public async Task<long> CacheGenerationAsync()
    {
        await using var context = await _user.Data.CreateDbContextAsync(default);
        return await _state.Query(context).Select(state => state.CacheGeneration).SingleAsync();
    }

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    public static InboxMessage Message(string id) => new(id, "sender@example.test", $"Message {id}", Now, false, "Preview");

    private sealed class Attempt(ITayOsUser user, JobKind kind, Guid jobId)
        : JobContext(new(jobId, Guid.NewGuid(), kind, 1, Alias, new(user.Id, jobId, Guid.NewGuid())),
            user, JobConnection.Required, 0, 0, null)
    {
        public override JobResult? PartialResult => null;

        protected override Task<bool> SaveCheckpointAsync(int checkpoint, int progress, string message, JobResult partialResult,
            CancellationToken cancellationToken) => throw new NotSupportedException();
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
