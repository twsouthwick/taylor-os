using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.Mail;
using TayOs.Components.Panes.News;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class PersistenceBoundaryTests
{
    [Fact]
    public async Task InboxSchedulerQueuesEachDueMailboxForItsOwnerWithoutADatabase()
    {
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        const string alias = "shared-alias";
        var time = new FakeTimeProvider();
        var interval = TimeSpan.FromMinutes(15);
        using var lifetime = new CancellationTokenSource();
        var ct = lifetime.Token;
        var store = Substitute.For<IInboxSyncScheduleStore>();
        store.ListDueAsync(time.GetUtcNow() - interval, ct)
            .Returns((IReadOnlyList<(TayOsUser, string)>)[(TestUsers.Identity(alice), alias), (TestUsers.Identity(bob), alias)]);
        var orchestrators = new Dictionary<Guid, IAgentOrchestratorService>
        {
            [alice] = Substitute.For<IAgentOrchestratorService>(),
            [bob] = Substitute.For<IAgentOrchestratorService>()
        };
        var registrations = new ServiceCollection().AddSingleton(store)
            .AddScoped(sp => orchestrators[sp.GetRequiredService<ICurrentUser>().User.Id]);
        registrations.AddTaylorOsExecutionScopes();
        using var services = registrations.BuildServiceProvider(validateScopes: true);
        using var scheduler = new InboxSyncScheduler(services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new InboxSyncOptions { Interval = interval }), time, NullLogger<InboxSyncScheduler>.Instance);

        Assert.Equal(2, await scheduler.EnqueueDueAsync(ct));

        var slot = time.GetUtcNow().UtcTicks / interval.Ticks;
        var request = new TabWorkRequest($"inbox-sync:{alias}:{slot}", "mail", "Scheduled Inbox sync",
            Kind: MailJobKinds.SyncInbox, ConnectionAlias: alias);
        await orchestrators[alice].Received(1).QueueAsync(request, ct);
        await orchestrators[bob].Received(1).QueueAsync(request, ct);
    }

    [Fact]
    public void TheHostAndPlatformDoNotReferenceProviderSdks()
    {
        Assembly[] assemblies = [typeof(ConnectedAccountResolver).Assembly, typeof(TabWorkRequest).Assembly,
            typeof(TayOsDbContext).Assembly, typeof(MailTab).Assembly];
        foreach (var assembly in assemblies)
        {
            Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => reference.Name is { } name
                && (name.StartsWith("Microsoft.Graph", StringComparison.Ordinal)
                    || name.StartsWith("Microsoft.Kiota", StringComparison.Ordinal)
                    || name.StartsWith("Google.Apis", StringComparison.Ordinal)));
        }
    }

    [Fact]
    public void TheHostUsesMicrosoftAndGoogleThroughTheirProviderAssemblies()
    {
        var references = typeof(ConnectedAccountResolver).Assembly.GetReferencedAssemblies();
        Assert.Contains(references, reference => reference.Name == "TayOs.Google");
        Assert.Contains(references, reference => reference.Name == "TayOs.Microsoft");
    }

    [Fact]
    public void OnlyDatabaseBootstrapAndSystemPathsMayBypassOwnerScoping()
    {
        string[] rawFactoryExemptions =
        [
            "TayOs.Data/Persistence/PostgresPersistence.cs", // Factory wiring.
            "TayOs.Data/Persistence/DatabaseMigrator.cs", // Startup migrations and their lock precede any owner.
            "TayOs.Data/Persistence/IUserDbContextFactory.cs", // Scopes each raw context to the current user.
            "TayOs.Data/Persistence/PostgresXmlRepository.cs", // The app-wide key ring has no owner.
            "TayOs.Data/Stores/AppUserStore.cs", // Sign-in resolves the owner before an owner scope exists.
            "TayOs.Data/Stores/DatabaseRetentionStore.cs", // Expiry and stale attempts span all owners.
            "TayOs.Data/Stores/PostgresJobSystemStore.cs" // The worker and schedulers consider all owners.
        ];
        string[] queryFilterExemptions =
        [
            "TayOs.Data/Stores/AppUserStore.cs",
            "TayOs.Data/Stores/DatabaseRetentionStore.cs",
            "TayOs.Data/Stores/PostgresJobSystemStore.cs"
        ];

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "taylor-os.slnx")))
        {
            root = root.Parent ?? throw new InvalidOperationException("The Taylor OS source checkout could not be found.");
        }

        var source = Path.Combine(root.FullName, "src");
        var violations = new List<string>();
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var path = Path.GetRelativePath(source, file).Replace('\\', '/');
            if (Path.GetExtension(path) is not (".cs" or ".razor") || path.Split('/').Any(part => part is "bin" or "obj"))
            {
                continue;
            }

            var text = File.ReadAllText(file);
            if (Regex.IsMatch(text, @"\b(?:IDbContextFactory|Add(?:Pooled)?DbContextFactory)\b")
                && !rawFactoryExemptions.Contains(path))
            {
                violations.Add($"{path} uses the raw context factory.");
            }
            if (Regex.IsMatch(text, @"\bIgnoreQueryFilters\b") && !queryFilterExemptions.Contains(path))
            {
                violations.Add($"{path} bypasses owner query filters.");
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void PersistenceConsumersDoNotRequestConcreteStoresOrContexts()
    {
        Type[] consumers =
        [
            typeof(JobWorker), typeof(JobExecution), typeof(PostgresAgentOrchestrator), typeof(SyncInboxJobHandler),
            typeof(InboxSyncScheduler), typeof(EmbedMessagesJobHandler), typeof(MailAgentRunner),
            typeof(ClassifyMessagesJobHandler), typeof(SummarizeMessagesJobHandler),
            typeof(MailTab), typeof(NewsTab), typeof(AccountsTab), typeof(MailboxToolsFactory), typeof(MailboxTools),
            typeof(SyncCalendarJobHandler), typeof(NewsRefreshJobHandler), typeof(NewsRefreshScheduler)
        ];
        Type[] forbidden =
        [
            typeof(InboxStore), typeof(ConnectedAccountStore), typeof(PostgresJobQueue), typeof(NewsSubscriptions),
            typeof(MailboxSelectionStore), typeof(MailboxOperationService), typeof(MessageEmbeddingStore),
            typeof(IDbContextFactory<TayOsDbContext>), typeof(TayOsDbContext)
        ];
        const BindingFlags members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        foreach (var consumer in consumers)
        {
            var dependencies = consumer.GetConstructors(members).SelectMany(ctor => ctor.GetParameters()).Select(p => p.ParameterType)
                .Concat(consumer.GetProperties(members).Where(p => p.IsDefined(typeof(InjectAttribute))).Select(p => p.PropertyType));
            Assert.All(dependencies, dependency =>
                Assert.False(forbidden.Contains(dependency), $"{consumer.Name} depends on concrete persistence: {dependency.Name}"));
        }
    }
}
