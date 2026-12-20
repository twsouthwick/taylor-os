using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Data;
using TayOs.Components;
using TayOs.Services;
using TayOs.Services.News;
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
        builder.TayOs.AddPlatform().AddNews();
        var registered = Describe(builder.Services);
        builder.AddDashboard();
        builder.TayOs.AddNews().AddPlatform();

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
