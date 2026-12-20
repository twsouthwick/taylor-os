using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests.Infrastructure;

/// <summary>
/// A migrated PostgreSQL database with two synthetic owners, the real Inbox and connected-account stores and the
/// durable orchestrator, for dashboard tests that render saved Inbox state. No job worker runs.
/// </summary>
internal sealed class InboxDatabaseTest(PostgresTestDatabase database) : IAsyncDisposable
{
    private static readonly DateTimeOffset Received = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    internal const string GoogleClientId = "synthetic-client.apps.googleusercontent.com";

    public ServiceProvider Services { get; private set; } = null!;
    public Guid OwnerId { get; private set; }
    public Guid OtherOwnerId { get; private set; }
    public FakeMailProvider Provider { get; } = new();
    public FaultInterceptor Faults { get; } = new();
    private IDbContextFactory<TayOsDbContext>? _factory;
    public IDbContextFactory<TayOsDbContext> Factory => _factory ??= database.CreateContextFactory(Faults);
    public IServiceProvider Alice => _alice.ServiceProvider;
    public IServiceProvider Bob => _bob.ServiceProvider;
    public InboxStore Inbox => Alice.GetRequiredService<InboxStore>();
    public IAgentOrchestratorService Orchestrator => Alice.GetRequiredService<IAgentOrchestratorService>();
    private AsyncServiceScope _alice;
    private AsyncServiceScope _bob;

    public IServiceProvider For(Guid ownerId) => ownerId == OwnerId ? Alice
        : ownerId == OtherOwnerId ? Bob
        : throw new ArgumentOutOfRangeException(nameof(ownerId));

    public static InboxMessage Message(string id, string subject, bool isRead = false) =>
        new(id, $"Sender {id} <{id}@example.test>", subject, Received.AddMinutes(id[0]), isRead, $"Preview of {subject}");

    public static async Task<InboxDatabaseTest> CreateAsync(PostgresFixture postgres)
    {
        var test = new InboxDatabaseTest(await postgres.CreateAppMigratedAsync());
        try
        {
            var users = new AppUserStore(test.Factory, TimeProvider.System);
            test.OwnerId = await users.ResolveAsync("https://login.example.test", "alice", null, default);
            test.OtherOwnerId = await users.ResolveAsync("https://login.example.test", "bob", null, default);
            test.Services = test.BuildServices();
            var scopes = test.Services.GetRequiredService<IServiceScopeFactory>();
            test._alice = await scopes.CreateUserScopeAsync(new TestCurrentUser(test.OwnerId).User);
            test._bob = await scopes.CreateUserScopeAsync(new TestCurrentUser(test.OtherOwnerId).User);
            return test;
        }
        catch
        {
            await test.DisposeAsync();
            throw;
        }
    }

    private ServiceProvider BuildServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<JobRunnerOptions>(_ => { });
        services.AddSingleton(Factory);
        services.AddSingleton<OwnerContexts>();
        services.AddTaylorOsExecutionScopes();
        PostgresJobSystemStore.Register(services);
        services.AddSingleton<JobSignals>();
        services.AddOwnerChanges();
        services.AddScoped<IUserDbContextFactory, UserDbContextFactory>();
        services.AddScoped<PostgresJobQueue>();
        services.AddScoped<IJobQueue>(provider => provider.GetRequiredService<PostgresJobQueue>());
        services.AddScoped<IAgentOrchestratorService, PostgresAgentOrchestrator>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton<ProtectedCache>();
        services.AddScoped<ConnectedAccountStore>();
        services.AddScoped<InboxStore>();
        services.AddScoped<InboxTriageStore>();
        services.AddScoped<InboxBriefingStore>();
        // Jobs can be queued for display; no worker runs them.
        services.AddSingleton(JobRegistration.For<DashboardJobPayload, SyncInboxJobHandler>(MailJobKinds.SyncInbox, replaySafe: true)
            with { Coalescing = JobCoalescing.SameKindAndConnection });
        services.AddPlatformJobRules();
        return services.BuildServiceProvider(validateScopes: true);
    }

    public async Task<(string Alias, ProviderAccountKey Mailbox)> ConnectAsync(Guid ownerId, string provider, string subject,
        bool cleanup = false)
    {
        var store = For(ownerId).GetRequiredService<ConnectedAccountStore>();
        Assert.Equal("connected", await store.SaveAsync(provider, null, new ProviderAccount(subject, $"{subject}@example.test"),
            new DelegatedTokens($"synthetic-access-{subject}", "synthetic-refresh", DateTimeOffset.UtcNow.AddHours(1), GoogleClientId), default,
            cleanupEnabled: cleanup,
            capabilities: provider == ConnectedAccountSettings.Graph
                ? ConnectedAccountCapabilities.Mail | ConnectedAccountCapabilities.Calendar : ConnectedAccountCapabilities.Mail));
        var account = (await store.ListAsync(default)).Single(a => a.Provider == provider && a.DisplayName == $"{subject}@example.test");
        return (account.Id, Provider.Seed(ownerId, subject, $"{subject}@example.test"));
    }

    /// <summary>Runs <paramref name="write"/> under a running synthetic job's lease and the connection's current grant.</summary>
    public async Task<T> WithSyntheticLeaseAsync<T>(Guid ownerId, string alias, Func<InboxWriteFence, Task<T>> write)
    {
        var id = Guid.NewGuid();
        var token = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await using var db = Factory.CreateDbContext();
        db.SetOwner(ownerId);
        db.Jobs.Add(new Job
        {
            OwnerId = ownerId, Id = id, ExecutionId = id, Kind = MailJobKinds.SyncInbox, ConnectionAlias = alias,
            Lane = $"fixture:{id:N}", IdempotencyKey = $"fixture:{id:N}", Payload = "{}",
            CreatedAt = now, UpdatedAt = now, AvailableAt = now, Status = WorkItemStatus.Running,
            LeaseToken = token, LeaseUntil = now.AddMinutes(2)
        });
        await db.SaveChangesAsync();
        try
        {
            var grant = await For(ownerId).GetRequiredService<ConnectedAccountStore>().GetGrantAsync(alias, default);
            return await write(new InboxWriteFence(grant!.Revision, new JobLease(ownerId, id, token)));
        }
        finally
        {
            await db.Jobs.Where(job => job.Id == id).ExecuteDeleteAsync();
        }
    }

    public async Task SeedAsync(Guid ownerId, string alias, params InboxMessage[] messages)
    {
        var batch = new InboxSyncBatch(messages, [], true, "cursor", false);
        var inbox = For(ownerId).GetRequiredService<InboxStore>();
        var result = await WithSyntheticLeaseAsync(ownerId, alias, fence => inbox.ApplyAsync(alias, batch, fence, default));
        Assert.Equal(InboxWriteResult.Saved, result.Result);
    }

    public async Task ClassifyAsync(Guid ownerId, string alias, params (string Id, MailCategory Category, MailSuggestion Suggestion)[] results)
    {
        var inbox = For(ownerId).GetRequiredService<InboxStore>();
        var read = await inbox.ReadMessagesAsync(alias, 50, default);
        await inbox.SaveAsync(alias, results.Select(result =>
        {
            var message = read.Single(m => m.Id.EndsWith(":" + result.Id, StringComparison.Ordinal));
            return new MailClassification(message.Id, message.Subject, result.Category, "Reason.", result.Suggestion);
        }).ToList(), default);
    }

    public async ValueTask DisposeAsync()
    {
        if (Services is not null)
        {
            if (_bob.ServiceProvider is not null)
            {
                await _bob.DisposeAsync();
            }
            if (_alice.ServiceProvider is not null)
            {
                await _alice.DisposeAsync();
            }
            await Services.DisposeAsync();
        }
        await database.DisposeAsync();
    }
}
