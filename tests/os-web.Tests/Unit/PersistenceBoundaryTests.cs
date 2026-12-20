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
    public void PersistenceConsumersDoNotRequestConcreteStoresOrContexts()
    {
        Type[] consumers =
        [
            typeof(JobWorker), typeof(WorkerJobExecution), typeof(PostgresAgentOrchestrator), typeof(SyncInboxJobHandler),
            typeof(AccountSyncScheduler), typeof(InboxTriageScheduler), typeof(EmbedMessagesJobHandler), typeof(MailAgentRunner),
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
