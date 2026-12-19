using System.Reflection;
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
            .Returns((IReadOnlyList<(Guid, string)>)[(alice, alias), (bob, alias)]);
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        var registrations = new ServiceCollection().AddSingleton(store).AddSingleton(orchestrator);
        registrations.AddTaylorOsExecutionScopes();
        using var services = registrations.BuildServiceProvider(validateScopes: true);
        using var scheduler = new InboxSyncScheduler(services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new InboxSyncOptions { Interval = interval }), time, NullLogger<InboxSyncScheduler>.Instance);

        Assert.Equal(2, await scheduler.EnqueueDueAsync(ct));

        var slot = time.GetUtcNow().UtcTicks / interval.Ticks;
        var request = new TabWorkRequest($"inbox-sync:{alias}:{slot}", "mail", "Scheduled Inbox sync",
            Kind: JobKind.SyncInbox, ConnectionAlias: alias);
        await orchestrator.Received(1).QueueAsync(alice, request, ct);
        await orchestrator.Received(1).QueueAsync(bob, request, ct);
    }

    [Fact]
    public void CoreDataAndPanesDoNotReferenceProviderSdks()
    {
        Assembly[] assemblies = [typeof(TabWorkRequest).Assembly, typeof(TayOsDbContext).Assembly, typeof(MailTab).Assembly];
        foreach (var assembly in assemblies)
        {
            Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => reference.Name is { } name
                && (name.StartsWith("Microsoft.Graph", StringComparison.Ordinal)
                    || name.StartsWith("Microsoft.Kiota", StringComparison.Ordinal)
                    || name.StartsWith("Google.Apis", StringComparison.Ordinal)));
        }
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
            typeof(OwnerScopedDbContextFactory), typeof(IDbContextFactory<TayOsDbContext>), typeof(TayOsDbContext)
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
