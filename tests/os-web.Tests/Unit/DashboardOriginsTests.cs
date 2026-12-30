using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class DashboardOriginsTests
{
    [Theory]
    [InlineData("/_blazor", true)]
    [InlineData("/_blazor", true, "https://127.0.0.1:5001")]
    [InlineData("/_blazor/negotiate", true, "HTTPS://127.0.0.1:5001")]
    [InlineData("/_blazor", true, "https://dashboard.example")]
    [InlineData("/_blazor", false, "https://127.0.0.1:5002")]
    [InlineData("/_blazor", false, "http://127.0.0.1:5001")]
    [InlineData("/_blazor", false, "https://sibling.example")]
    [InlineData("/_blazor", false, "null")]
    [InlineData("/_blazor", false, "https://127.0.0.1:5001/path")]
    [InlineData("/_blazor/disconnect", false, "https://127.0.0.1:5001", "https://127.0.0.1:5001")]
    [InlineData("/sign-in", true, "https://sibling.example")]
    public async Task OnlyTrustedBrowserOriginsCanReachBlazor(string path, bool allowed, params string[] origin)
    {
        // Arrange
        var origins = new DashboardOrigins(new() { AllowedOrigins = "https://dashboard.example" });
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("127.0.0.1", 5001);
        context.Request.Path = path;
        if (origin.Length > 0)
        {
            context.Request.Headers.Origin = origin;
        }

        var reached = false;

        // Act
        await origins.RejectUntrustedAsync(context, _ => { reached = true; return Task.CompletedTask; });

        // Assert
        Assert.Equal(allowed, reached);
        Assert.Equal(allowed ? StatusCodes.Status200OK : StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("http://dashboard.example")]
    [InlineData("*")]
    public void RegisteringAnInvalidOriginFailsBeforeTheDashboardStarts(string origin)
    {
        // Arrange
        var settings = new ConfigurationManager { [DashboardOrigins.EnvironmentVariable] = origin };
        var services = new ServiceCollection();

        // Act
        var failure = Record.Exception(() => services.AddDashboardOrigins(settings));

        // Assert
        Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains(DashboardOrigins.EnvironmentVariable, failure.Message);
    }
}
