using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class UserJobsLinkTests
{
    [Fact]
    public async Task TheLinkGivesTheUserItsOwnJobsWithoutBuildingAdmissionPolicies()
    {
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

        await new UserJobsLink().AddFeaturesAsync(new Context(user, services), () =>
        {
            next = true;
            return ValueTask.CompletedTask;
        }, default);

        Assert.True(next);
        Assert.IsType<AgentOrchestrator>(user.Jobs);
        Assert.IsType<JobQueue>(user.JobQueue);
        Assert.IsType<UserJobStateStore>(user.JobStates);
        Assert.IsType<JobLogReader>(user.JobLogs);
        Assert.Equal(0, policies);
    }

    [Fact]
    public async Task TheScopedWorkItemsReadTheScopesUserOnlyWhenCalled()
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddTayOsUserHost();
        builder.Services.AddTaylorOsExecutionScopes();
        builder.TayOs.AddJobs();
        await using var services = builder.Services.BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();

        var jobs = scope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
        var logs = scope.ServiceProvider.GetRequiredService<IJobLogReader>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => jobs.GetAllAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => logs.ReadAsync(Guid.NewGuid().ToString(), default));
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
