using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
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
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(DashboardHost).Assembly.GetName().Name,
            EnvironmentName = "Development"
        });
        builder.Configuration["ConnectionStrings:taylordb"] = "Host=localhost;Database=unused";

        builder.AddDashboard();
        builder.TayOs.AddPlatform().AddNews();
        var registered = Describe(builder.Services);
        builder.AddDashboard();
        builder.TayOs.AddNews().AddPlatform();

        Assert.Equal(registered, Describe(builder.Services));
    }

    private static string[] Describe(IServiceCollection services) =>
    [
        .. services.Select(d => $"{d.Lifetime} {d.ServiceType} {d.ServiceKey} " +
            (d.IsKeyedService
                ? d.KeyedImplementationType?.ToString() ?? d.KeyedImplementationInstance?.GetType().ToString() ?? "factory"
                : d.ImplementationType?.ToString() ?? d.ImplementationInstance?.GetType().ToString() ?? "factory"))
    ];
}
