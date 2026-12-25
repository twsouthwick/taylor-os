using Microsoft.Agents.AI;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Fakes;
using Xunit;

namespace TayOs.Tests.Infrastructure;

/// <summary>
/// A migrated PostgreSQL database with two synthetic owners and the mail module from <c>AddMail()</c>, with the platform
/// job queue and connected accounts. Every mail account is bound by <see cref="Provider"/>, and the Inbox is filled by
/// running the module's own sync job against it. No job worker runs unless a test starts one.
/// </summary>
internal sealed class InboxDatabaseTest(PostgresTestDatabase database) : IAsyncDisposable
{
    private static readonly DateTimeOffset Received = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    internal const string GoogleClientId = "synthetic-client.apps.googleusercontent.com";

    private readonly Dictionary<(Guid, string), ProviderAccountKey> _mailboxes = [];
    private AsyncServiceScope _alice;
    private AsyncServiceScope _bob;
    private AsyncServiceScope _system;

    public ServiceProvider Services { get; private set; } = null!;
    public Guid OwnerId { get; private set; }
    public Guid OtherOwnerId { get; private set; }
    public FakeMailProvider Provider { get; } = new();
    public FaultInterceptor Faults { get; } = new();
    public IDbContextFactory<TayOsDbContext> Factory { get; private set; } = null!;
    public IServiceProvider Alice => _alice.ServiceProvider;
    public IServiceProvider Bob => _bob.ServiceProvider;
    public IServiceProvider System => _system.ServiceProvider;
    /// <summary>Answers Copilot runs, unless the test registered its own agent factory.</summary>
    public AIAgent? Agent { get; set; }

    /// <summary>Runs while the default agent factory starts an agent, before the prompt is sent.</summary>
    public Func<CancellationToken, Task>? OnAgentStart { get; set; }
    public IMailInbox Inbox => Alice.GetRequiredService<ITayOsUser>().Mail.Inbox;
    public IAgentOrchestratorService Orchestrator => Alice.GetRequiredService<ITayOsUser>().Jobs;

    public IServiceProvider For(Guid ownerId) => ownerId == OwnerId ? Alice
        : ownerId == OtherOwnerId ? Bob
        : throw new ArgumentOutOfRangeException(nameof(ownerId));

    public static InboxMessage Message(string id, string subject, bool isRead = false) =>
        new(id, $"Sender {id} <{id}@example.test>", subject, Received.AddMinutes(id[0]), isRead, $"Preview of {subject}");

    /// <param name="configure">Registers test doubles, such as the Copilot agent factory, before the module.</param>
    public static async Task<InboxDatabaseTest> CreateAsync(PostgresFixture postgres, Action<IServiceCollection>? configure = null,
        bool includeSyntheticProvider = false, bool optInToAI = true)
    {
        var test = new InboxDatabaseTest(await postgres.CreateEmptyAsync());
        try
        {
            await test.InitializeAsync(configure, includeSyntheticProvider, optInToAI);
            return test;
        }
        catch
        {
            await test.DisposeAsync();
            throw;
        }
    }

    private async Task InitializeAsync(Action<IServiceCollection>? configure, bool includeSyntheticProvider, bool optInToAI)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        var services = builder.Services;
        services.AddLogging();
        services.AddOwnerChanges();
        configure?.Invoke(services);
        services.TryAddSingleton<IAgentFactory>(new Agents(this));
        UserMailOverrides.Register(builder.TayOs.AddMail()).AddUserCopilot().AddJobs().AddUserFeatures()
            .AddSystemDbContextFactory().AddJobStateStore().AddConnectedAccountState();
        builder.RegisterTestAccountProviders();
        if (includeSyntheticProvider)
        {
            SyntheticAccountModel.Register(builder.TayOs);
            var kind = new AccountProviderKind("fake", "Fake");
            // Like any provider, it requests scopes for its features, so the grant scope filter keeps the ones granted.
            builder.TayOs.AddAccountProvider<FakeAccountProvider, SyntheticAccountRow>(kind,
                    _ => AccountProviderConfiguration.NotConfigured(kind))
                .AddAccountScopes(kind.Id, ConnectedAccountAccess.MailRead, ["mail.read"], typeof(IInboxChangesFeature),
                    typeof(IMailFoldersFeature), typeof(IConversationFeature), typeof(IRawMessageFeature))
                .AddAccountScopes(kind.Id, ConnectedAccountAccess.MailWrite, ["mail.write"], typeof(IMailMoveFeature));
        }
        await using (var model = services.BuildServiceProvider())
        {
            Factory = database.CreateContextFactory(model.GetServices<IDbModelBuilderPlugin>(), [Faults, .. model.GetServices<IInterceptor>()]);
        }

        services.AddSingleton(Factory);
        services.AddSingleton<OwnerContexts>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton<ProtectedCache>();
        services.AddHybridCache();
        services.AddSingleton<ISharedCache, SharedCache>();
        services.AddTaylorOsExecutionScopes();
        services.AddPostgresModuleServices();
        services.AddScoped<IUserDbContextFactory, UserDbContextFactory>();
        services.AddJobSystemStore();
        builder.TayOs.AddConnectedAccountResolver();
        services.AddSingleton<ConnectedAccountScopes>();
        services.TryAddSingleton(new ConnectedAccountSettings(builder.TayOs.AccountProviders,
            name => name == "GOOGLE_CLIENT_ID" ? GoogleClientId : null));
        foreach (var definition in builder.TayOs.AccountProviders.ToArray())
        {
            var provider = definition.Kind.Id;
            services.RemoveAllKeyed<IAccountProvider>(provider);
            services.RemoveAllKeyed<AccountProviderMetadata>(provider);
            services.AddKeyedSingleton<IAccountProvider>(provider, new FakeAccountProvider(Provider, definition.Kind));
            services.AddKeyedSingleton(provider, FakeAccountProvider.MetadataFor(provider));
        }
        builder.TayOs.UseFakeAccountLinks(optIn: false);
        services.AddHttpClient();
        var migrations = new ServiceCollection();
        foreach (var descriptor in services)
        {
            migrations.Add(descriptor);
        }
        await PostgresTestDatabase.ApplyMigrationsAsync(Factory, migrations);
        Services = services.BuildServiceProvider(validateScopes: true);

        var users = new AppUserStore(Factory, TimeProvider.System);
        OwnerId = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        OtherOwnerId = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var scopes = Services.GetRequiredService<IServiceScopeFactory>();
        _alice = await scopes.CreateUserScopeAsync(TestUsers.Identity(OwnerId));
        _bob = await scopes.CreateUserScopeAsync(TestUsers.Identity(OtherOwnerId));
        _system = await scopes.CreateSystemScopeAsync();
        if (optInToAI)
        {
            foreach (var owner in new[] { Alice, Bob })
            {
                var choices = owner.GetRequiredService<ITayOsUser>().Providers;
                await choices.SetEnabledAsync(CopilotChatClient.Provider.Id, true, default);
                await choices.SetEnabledAsync(UserEmbeddingGenerator.Provider.Id, true, default);
            }
        }
    }

    /// <summary>Connects a synthetic mailbox for <paramref name="ownerId"/>, with cleanup moves enabled when asked.</summary>
    public async Task<(string Alias, ProviderAccountKey Mailbox)> ConnectAsync(Guid ownerId, string provider, string subject,
        bool cleanup = false)
    {
        var owner = For(ownerId);
        await owner.GetRequiredService<ITayOsUser>().Providers.SetEnabledAsync(provider, true, default);
        var store = owner.GetRequiredService<AccountConnections>();
        var access = ConnectedAccountAccess.MailRead;
        if (provider == ConnectedAccountProviders.Graph)
        {
            access |= ConnectedAccountAccess.CalendarRead | ConnectedAccountAccess.CalendarWrite;
        }
        if (cleanup)
        {
            access |= ConnectedAccountAccess.MailWrite;
        }
        Assert.Equal("connected", await store.SaveAsync(provider, null, new ProviderAccount(subject, $"{subject}@example.test"),
            new DelegatedTokens($"synthetic-access-{subject}", "synthetic-refresh", DateTimeOffset.UtcNow.AddHours(1), GoogleClientId), default,
            access: access));
        var account = (await owner.GetRequiredService<ITayOsUser>().ReadAccountsAsync(default))
            .Single(a => a.Provider.Id == provider && a.DisplayName == $"{subject}@example.test");
        var mailbox = Provider.Seed(ownerId, subject, $"{subject}@example.test");
        _mailboxes[(ownerId, account.Alias)] = mailbox;
        return (account.Alias, mailbox);
    }

    public ProviderAccountKey Mailbox(Guid ownerId, string alias) => _mailboxes[(ownerId, alias)];

    /// <summary>Delivers <paramref name="messages"/> to the synthetic mailbox and syncs them into the Inbox, then forgets the reads.</summary>
    public async Task SeedAsync(Guid ownerId, string alias, params InboxMessage[] messages)
    {
        Provider.Deliver(Mailbox(ownerId, alias), messages);
        var outcome = await SyncAsync(ownerId, alias);
        Assert.Equal(0, outcome.Result.FailedSteps);
        Provider.InboxReads.Clear();
    }

    /// <summary>Queues and runs one Inbox sync for the account.</summary>
    public async Task<JobOutcome> SyncAsync(Guid ownerId, string alias)
    {
        var job = await For(ownerId).GetRequiredService<ITayOsUser>().Jobs.QueueAsync(
            new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail", "Refresh Inbox", Kind: MailJobKinds.SyncInbox, ConnectionAlias: alias));
        return await RunAsync(Guid.Parse(job.Id));
    }

    /// <summary>Saves classifications for the owner's synced messages, by provider message id.</summary>
    public async Task ClassifyAsync(Guid ownerId, string alias, params (string Id, MailCategory Category, MailSuggestion Suggestion)[] results)
    {
        var owner = For(ownerId);
        var read = await owner.GetRequiredService<ITayOsUser>().Mail.Content.ReadMessagesAsync(alias, 50, default);
        await owner.GetRequiredService<ITayOsUser>().Mail.Classifications.SaveAsync(alias, results.Select(result =>
        {
            var message = read.Single(m => m.Id.EndsWith(":" + result.Id, StringComparison.Ordinal));
            return new MailClassification(message.Id, message.Subject, result.Category, "Reason.", result.Suggestion);
        }).ToList(), default);
    }

    /// <summary>Claims the next available job, which must be <paramref name="expected"/>.</summary>
    public async Task<JobSnapshot> ClaimAsync(Guid? expected = null)
    {
        var job = Assert.IsType<JobSnapshot>(await System.GetRequiredService<IJobClaimStore>().ClaimAsync(default));
        if (expected is { } id)
        {
            Assert.Equal(id, job.Id);
        }
        return job;
    }

    /// <summary>Claims and runs <paramref name="expected"/> as the worker would, then records its outcome.</summary>
    public async Task<JobOutcome> RunAsync(Guid expected, CancellationToken ct = default) =>
        await RunClaimedAsync(await ClaimAsync(expected), ct);

    /// <summary>Runs a claimed job in its owner's scope without recording an outcome, so its lease stays held.</summary>
    public async Task<JobOutcome> ExecuteAsync(JobSnapshot job, CancellationToken ct = default)
    {
        var entry = Assert.Single(Services.GetServices<JobRegistration>(), registration => registration.Kind == job.Kind);
        await using var scope = await Services.CreateUserScopeAsync(job.OwnerId);
        return await entry.RunAsync(scope.ServiceProvider, job.Payload,
            TestUsers.ExecutionIn(scope.ServiceProvider, entry, job, System.GetRequiredService<IJobLeaseStore>()), ct);
    }

    /// <summary>Runs a claimed job and records the outcome; a failure is recorded, then rethrown.</summary>
    public async Task<JobOutcome> RunClaimedAsync(JobSnapshot job, CancellationToken ct = default)
    {
        var leases = System.GetRequiredService<IJobLeaseStore>();
        try
        {
            var outcome = await ExecuteAsync(job, ct);
            Assert.True(await leases.FinishAsync(job, outcome.Result.FailedSteps == 0 ? WorkItemStatus.Completed : WorkItemStatus.Failed,
                outcome.Message, null, outcome.Result, TimeSpan.Zero, default));
            return outcome;
        }
        catch (JobFailureException failure)
        {
            await leases.FinishAsync(job, failure is JobReconnectException ? WorkItemStatus.Reconnect : WorkItemStatus.Failed,
                failure.Message, failure.ErrorCode, null, TimeSpan.Zero, default);
            throw;
        }
    }

    private sealed class Agents(InboxDatabaseTest test) : IAgentFactory
    {
        public async ValueTask<AIAgent> CreateAsync(Guid ownerId, AgentRequest request, CancellationToken cancellationToken)
        {
            var agent = test.Agent ?? throw new InvalidOperationException("The test didn't set an agent.");
            if (test.OnAgentStart is { } onStart) await onStart(cancellationToken);
            return agent;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Services is not null)
        {
            foreach (var scope in new[] { _system, _bob, _alice })
            {
                if (scope.ServiceProvider is not null)
                {
                    await scope.DisposeAsync();
                }
            }
            await Services.DisposeAsync();
        }
        await database.DisposeAsync();
    }
}
