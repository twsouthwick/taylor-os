using System.Reflection;
using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components;
using TayOs.Components.Panes;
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
    public async Task NewsTabAddsAndReloadsForTheSignedInOwnerWithoutADatabase()
    {
        await using var context = new BunitContext();
        var owner = Guid.NewGuid();
        const string url = "https://feeds.example.test/news";
        var store = Substitute.For<INewsSubscriptionStore>();
        var saved = new NewsSubscriptionView(Guid.NewGuid(), url, "Test feed", null, null, false, null, null, 1);
        var feeds = new List<NewsSubscriptionView>();
        store.ListAsync(owner, Arg.Any<CancellationToken>()).Returns(_ => feeds.ToList());
        store.ReadDigestAsync(owner, Arg.Any<CancellationToken>()).Returns(new List<NewsDigestEntry>());
        store.AddAsync(owner, url, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            feeds.Add(saved);
            return true;
        });
        context.Services.AddSingleton(store);
        context.Services.AddSingleton(Substitute.For<IPaneFailures>());
        context.Services.AddSingleton(Substitute.For<IAgentOrchestratorService>());
        context.AddAuthorization().SetAuthorized("alice").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));

        var tab = context.Render<NewsTab>(parameters => parameters.Add(p => p.Context, new PaneViewContext([], null, default, default)));
        tab.WaitForAssertion(() => Assert.False(tab.Find("input[type=url]").HasAttribute("disabled")));
        tab.Find("input[type=url]").Change(url);
        tab.Find("form").Submit();

        tab.WaitForAssertion(() =>
        {
            Assert.Contains("Feed added.", tab.Markup);
            Assert.Contains("Test feed", tab.Markup);
        });
        await store.Received(1).AddAsync(owner, url, Arg.Any<CancellationToken>());
        await store.Received(2).ListAsync(owner, Arg.Any<CancellationToken>());
    }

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
        using var scheduler = new InboxSyncScheduler(store, orchestrator, Options.Create(new InboxSyncOptions { Interval = interval }),
            time, NullLogger<InboxSyncScheduler>.Instance);

        Assert.Equal(2, await scheduler.EnqueueDueAsync(ct));

        var slot = time.GetUtcNow().UtcTicks / interval.Ticks;
        var request = new TabWorkRequest($"inbox-sync:{alias}:{slot}", "mail", "Scheduled Inbox sync",
            Kind: JobKind.SyncInbox, ConnectionAlias: alias);
        await orchestrator.Received(1).QueueAsync(alice, request, ct);
        await orchestrator.Received(1).QueueAsync(bob, request, ct);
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
