using System.Security.Claims;
using System.Text.Encodings.Web;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using TayOs.Components.Panes;
using TayOs.Data;
using TayOs.Google;
using TayOs.Models;
using TayOs.Providers.Microsoft;
using TayOs.Rss;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class ProviderStartupTests
{
    private const string TestScheme = "ProviderStartup";
    private const string OwnerHeader = "X-Test-Owner";

    [PostgresTheory]
    [InlineData(null)]
    [InlineData(ConnectedAccountProviders.Google)]
    [InlineData(ConnectedAccountProviders.Graph)]
    [InlineData("rss")]
    public async Task DashboardAndWorkerStartWithOnlyTheConfiguredProviders(string? provider)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = timeout.Token;
        // Each case owns its PostgreSQL container. No database needs to be dropped between configurations.
        await using var postgres = await PostgresFixture.BuildAppAsync(ct);
        await postgres.StartAsync(ct);
        await postgres.ResourceNotifications.WaitForResourceHealthyAsync("postgres", WaitBehavior.StopOnResourceUnavailable, ct);
        var connection = new NpgsqlConnectionStringBuilder(await postgres.GetConnectionStringAsync("postgres", ct)
            ?? throw new InvalidOperationException("The test PostgreSQL resource did not expose a connection string."))
        {
            Database = "postgres"
        };

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(DashboardHost).Assembly.GetName().Name,
            EnvironmentName = Environments.Development
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:taylordb"] = connection.ConnectionString,
            ["JobRunner:PollInterval"] = "00:00:00.050"
        });
        builder.WebHost.UseTestServer();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAuthentication(options => options.DefaultAuthenticateScheme = TestScheme)
            .AddScheme<AuthenticationSchemeOptions, TestAuthentication>(TestScheme, _ => { });
        var settings = new Dictionary<string, string?>
        {
            ["TAYOS_CONNECTED_ACCOUNTS_ORIGIN"] = "https://dashboard.example.test",
            ["GOOGLE_CLIENT_ID"] = "synthetic.apps.googleusercontent.com",
            ["GOOGLE_CLIENT_SECRET"] = "synthetic",
            ["GRAPH_CLIENT_ID"] = "5fbae74a-af4a-4a65-a481-941aaf461bf8",
            ["GRAPH_TENANT_ID"] = "common",
            ["GRAPH_CLIENT_SECRET"] = "synthetic"
        };
        await using var app = DashboardHost.Build(builder, tayOs =>
        {
            switch (provider)
            {
                case ConnectedAccountProviders.Google: tayOs.AddGoogle(); break;
                case ConnectedAccountProviders.Graph: tayOs.AddMicrosoft(); break;
                case "rss": tayOs.AddRss(); break;
            }
        }, settings.GetValueOrDefault);
        await app.StartAsync(ct);

        var owner = await app.Services.GetRequiredService<AppUserStore>()
            .ResolveAsync("https://issuer.example.test", "test-owner", null, ct);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add(OwnerHeader, owner.ToString());
        Assert.Contains("<title>Dashboard</title>", await client.GetStringAsync("/", ct), StringComparison.Ordinal);

        await using var user = app.Services.CreateUserScope(owner);
        var services = user.ServiceProvider;
        Assert.Empty(services.GetRequiredService<ConnectedAccountSettings>().Diagnostics);
        string[] expectedAccountProviders = provider is ConnectedAccountProviders.Google or ConnectedAccountProviders.Graph
            ? [provider] : [];
        Assert.Equal(expectedAccountProviders.Select(id => $"/auth/accounts/{id}/connect"),
            services.GetRequiredService<IAccountsPaneSource>().EnabledProviders.Select(account => account.ConnectAction));
        var feed = services.GetRequiredService<FeedSourceBinder>().Bind(FeedSourceKind.Feed, new Uri("https://feed.example.test/rss"));
        Assert.Equal(provider == "rss", feed.Has<IFeedEntriesFeature>());
        if (provider != "rss")
            Assert.Equal(FeatureUnavailableReason.NotSupported, Assert.Throws<FeatureUnavailableException>(
                () => feed.Require<IFeedEntriesFeature>()).Reason);

        var jobs = services.GetRequiredService<IAgentOrchestratorService>();
        var queued = await jobs.QueueAsync(new("startup-probe", "dashboard", "Provider startup test"), ct);
        using var workerDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var workerTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct, workerDeadline.Token);
        WorkItemProgress? job;
        do
        {
            job = await jobs.GetByIdAsync(queued.Id, workerTimeout.Token);
            if (job?.Status is WorkItemStatus.Queued or WorkItemStatus.Running)
                await Task.Delay(TimeSpan.FromMilliseconds(50), workerTimeout.Token);
        } while (job?.Status is WorkItemStatus.Queued or WorkItemStatus.Running);

        Assert.Equal(WorkItemStatus.Completed, job?.Status);
        await app.StopAsync(ct);
    }

    private sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Guid.TryParse(Request.Headers[OwnerHeader], out var owner))
                return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([new Claim(OwnerIdentity.ClaimType, owner.ToString())], TestScheme);
            return Task.FromResult(AuthenticateResult.Success(new(new ClaimsPrincipal(identity), TestScheme)));
        }
    }
}
