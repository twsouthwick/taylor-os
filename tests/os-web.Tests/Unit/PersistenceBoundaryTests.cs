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
        // Arrange
        Type[] consumers =
        [
            typeof(JobWorker), typeof(WorkerJobContext), typeof(AgentOrchestrator), typeof(AccountSyncScheduler),
            typeof(MailTab), typeof(NewsTab), typeof(AccountsTab), typeof(MailboxToolsFactory), typeof(MailboxTools)
        ];
        Type[] forbidden =
        [
            typeof(AccountConnections), typeof(JobQueue),
            typeof(IDbContextFactory<TayOsDbContext>), typeof(TayOsDbContext)
        ];
        const BindingFlags members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        // Act
        var violations = consumers.SelectMany(consumer => consumer.GetConstructors(members)
                .SelectMany(ctor => ctor.GetParameters()).Select(p => p.ParameterType)
                .Concat(consumer.GetProperties(members).Where(p => p.IsDefined(typeof(InjectAttribute))).Select(p => p.PropertyType))
                .Where(forbidden.Contains)
                .Select(dependency => $"{consumer.Name} depends on concrete persistence: {dependency.Name}"))
            .ToList();

        // Assert
        Assert.Empty(violations);
    }
}
