using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class UserJobsLinkTests
{
    [Fact]
    public async Task DashboardEnqueueUsesTheConfiguredQueueWithoutOpeningStorage()
    {
        // Arrange
        var queue = new InMemoryJobQueue(TimeProvider.System);
        await using var host = new TayOsTestHost().With<TayOs.Services.IJobQueue>(queue).Configure(tayOs =>
        {
            tayOs.Builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
            tayOs.AddJobs();
        });
        await using var user = await host.OpenUserAsync();
        var request = new TabWorkRequest("fixture", "Today", "Analyze");

        // Act
        var progress = await user.Jobs.QueueAsync(request);

        // Assert
        Assert.Equal(WorkItemStatus.Queued, progress.Status);
        Assert.Equal(new InMemoryJobQueue.EnqueuedJob(request, progress), Assert.Single(queue.Jobs));
        Assert.True(progress.ReplaySafe);
    }

    [Fact]
    public async Task TheLinkGivesTheUserItsOwnJobsWithoutBuildingAdmissionPolicies()
    {
        // Arrange
        var policies = 0;
        await using var services = new ServiceCollection()
            .AddSingleton<JobSignals>()
            .AddSingleton(new ProtectedJobData(new EphemeralDataProtectionProvider()))
            .AddSingleton<IOwnerChangePublisher>(new OwnerChanges(TimeProvider.System, NullLogger<OwnerChanges>.Instance))
            .AddScoped<IJobAdmissionPolicy>(_ =>
            {
                policies++;
                throw new InvalidOperationException("Opening a user must not build admission policies.");
            })
            .BuildServiceProvider();
        var user = new User(Guid.NewGuid(), new FeatureCollection());
        var next = false;

        // Act
        await new UserJobsLink().AddFeaturesAsync(new Context(user, services), () =>
        {
            next = true;
            return ValueTask.CompletedTask;
        }, default);

        // Assert
        Assert.True(next);
        Assert.IsType<AgentOrchestrator>(user.Jobs);
        Assert.IsType<JobQueue>(user.JobQueue);
        Assert.IsType<UserJobStateStore>(user.JobStates);
        Assert.IsType<JobLogReader>(user.JobLogs);
        Assert.Equal(0, policies);
    }

    private sealed record User(Guid Id, IFeatureCollection Features) : ITayOsUser
    {
        public IChangeToken ChangeToken => new CancellationChangeToken(CancellationToken.None);
    }

    private sealed record Context(ITayOsUser Host, IServiceProvider Services) : IUserFeatureContext
    {
        public void Watch(ChangeTopic topic) { }
    }
}
