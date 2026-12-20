using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Data;
using TayOs.Components;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.AgentRuns;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class HostRegistrationTests
{
    [Fact]
    public void RegistrationsAddNothingWhenCalledAgain()
    {
        var builder = NewBuilder();
        builder.AddDashboard();
        builder.TayOs.AddPlatform().AddNews().AddCalendar();
        var registered = Describe(builder.Services);
        builder.AddDashboard();
        builder.TayOs.AddCalendar().AddNews().AddPlatform();

        Assert.Equal(registered, Describe(builder.Services));
    }

    [Fact]
    public void NewsResolvesItsJobsWithoutTheDashboard()
    {
        var builder = NewBuilder();
        builder.TayOs.AddPlatform().AddNews();
        using var services = builder.Services.BuildServiceProvider();
        using var scope = services.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IJobHandler<NewsRefreshPayload>>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IArticleReader>());
    }

    [Fact]
    public void JobsKeepASuppliedSignalsInstance()
    {
        var builder = NewBuilder();
        var signals = new JobSignals();
        builder.Services.AddSingleton(signals);

        builder.TayOs.AddJobs();

        Assert.Same(signals, Assert.Single(builder.Services, d => d.ServiceType == typeof(JobSignals)).ImplementationInstance);
        Assert.Contains(builder.Services, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(JobWorker));
    }

    [Fact]
    public async Task TheHostRegistersEachKindsAdmissionRulesAndAccountSyncSchedules()
    {
        await using var app = DashboardHost.Build(NewBuilder(), DashboardHost.RegisterProviders, _ => null);
        var registrations = app.Services.GetServices<JobRegistration>().ToArray();

        // The queue tests construct PostgresJobQueue with these rules, so they must match what the host registers.
        Assert.Equal(registrations.Length, registrations.Select(r => r.Kind).Distinct().Count());
        foreach (var expected in TestJobRegistrations.Platform)
        {
            var registered = Assert.Single(registrations, r => r.Kind == expected.Kind);
            Assert.Equal((expected.Lane, expected.Coalescing, expected.Connection), (registered.Lane, registered.Coalescing, registered.Connection));
            var confirm = new TabWorkRequest("request", "mail", "Apply", Kind: expected.Kind, PreviewJobId: Guid.NewGuid());
            Assert.Equal(expected.IdempotencyKey?.Invoke(confirm), registered.IdempotencyKey?.Invoke(confirm));
        }
        var calendarApply = Assert.Single(registrations, r => r.Kind == CalendarJobKinds.ApplyCalendarChanges);
        Assert.False(calendarApply.ReplaySafe);
        Assert.NotNull(calendarApply.IdempotencyKey);
        var agentRun = Assert.Single(registrations, r => r.PayloadType == typeof(AgentRunPayload));
        Assert.Equal((true, "agent-runs", JobConnection.None, JobCoalescing.None),
            (agentRun.ReplaySafe, agentRun.Lane, agentRun.Connection, agentRun.Coalescing));
        Assert.All(registrations.Where(r => r != calendarApply && r != agentRun && !TestJobRegistrations.Platform.Any(e => e.Kind == r.Kind)),
            r => Assert.Equal((null, JobCoalescing.None, null, JobConnection.Required), (r.Lane, r.Coalescing, r.IdempotencyKey, r.Connection)));

        Assert.Equal([(CalendarJobKinds.SyncCalendar, typeof(ICalendarReadFeature)), (MailJobKinds.SyncInbox, typeof(IInboxChangesFeature))],
            app.Services.GetServices<AccountSyncSchedule>().Select(s => (s.Kind, s.Feature)).OrderBy(s => s.Kind.Name));
    }

    [Fact]
    public void CopilotRegistersItsFactoryAlongsideOtherOptionsValidators()
    {
        var services = new ServiceCollection();
        services.AddOptions<CopilotOptions>().Validate(_ => true);

        services.AddTayOsCopilot();

        Assert.Contains(services, d => d.ServiceType == typeof(IAgentFactory) && d.ImplementationType == typeof(CopilotAgentFactory));
    }

    private static WebApplicationBuilder NewBuilder()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(DashboardHost).Assembly.GetName().Name,
            EnvironmentName = "Development"
        });
        builder.Configuration["ConnectionStrings:taylordb"] = "Host=localhost;Database=unused";
        return builder;
    }

    private static string[] Describe(IServiceCollection services) =>
    [
        .. services.Select(d => $"{d.Lifetime} {d.ServiceType} {d.ServiceKey} " +
            (d.IsKeyedService
                ? d.KeyedImplementationType?.ToString() ?? d.KeyedImplementationInstance?.GetType().ToString() ?? "factory"
                : d.ImplementationType?.ToString() ?? d.ImplementationInstance?.GetType().ToString() ?? "factory"))
    ];
}
