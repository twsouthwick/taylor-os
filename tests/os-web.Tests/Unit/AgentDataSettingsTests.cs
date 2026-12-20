using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components;
using TayOs.Data;
using TayOs.Services;
using TayOs.Services.AgentRuns;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class AgentDataSettingsTests
{
    [Fact]
    public async Task SettingsDiscloseDataUseBeforeAcceptingAnAntiforgeryProtectedOptIn()
    {
        var consent = Substitute.For<IAgentInferenceConsent>();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ApplicationName = typeof(App).Assembly.GetName().Name });
        builder.WebHost.UseTestServer();
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();
        builder.Services.AddAuthentication("test").AddCookie("test");
        builder.Services.AddAuthorizationBuilder().AddPolicy(OwnerIdentity.Policy, policy => policy.RequireAuthenticatedUser());
        builder.Services.AddTaylorOsExecutionScopes();
        builder.Services.AddSingleton(consent);
        await using var app = builder.Build();
        app.UseAuthentication();
        var owner = Guid.NewGuid();
        app.Use((HttpContext context, RequestDelegate next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(OwnerIdentity.ClaimType, owner.ToString())], "test"));
            return next(context);
        });
        app.UseHttpCurrentUser();
        app.UseAuthorization();
        app.UseAntiforgery();
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
        await app.StartAsync();
        using var client = app.GetTestClient();
        const string path = "/settings/agent-data";
        using var page = await client.GetAsync(path);
        page.EnsureSuccessStatusCode();
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("are sent to hosted GitHub Copilot", html);
        Assert.Contains("finished jobs expire after 30 days", html);
        Assert.Contains("name=\"_handler\" value=\"allow-agent-inference\"", html);
        await consent.DidNotReceiveWithAnyArgs().SetAsync(default, default);

        using var unsigned = await client.PostAsync(path, Form());
        Assert.Equal(HttpStatusCode.BadRequest, unsigned.StatusCode);
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Cookie",
            Assert.Single(page.Headers.GetValues("Set-Cookie")).Split(';')[0]);
        using var allowed = await client.PostAsync(path, Form(token));
        allowed.EnsureSuccessStatusCode();
        await consent.Received(1).SetAsync(true, Arg.Any<CancellationToken>());

        static FormUrlEncodedContent Form(string? token = null) => new(
            [new("_handler", "allow-agent-inference"), new("__RequestVerificationToken", token ?? string.Empty)]);
    }
}
