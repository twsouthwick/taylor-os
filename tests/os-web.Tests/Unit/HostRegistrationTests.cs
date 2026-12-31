using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using TayOs.Accounts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Agents;
using TayOs.Provider.Google;
using TayOs.Provider.Rss;
using TayOs.Plugins;
using TayOs.Provider.Microsoft;
using TayOs.Components;
using TayOs.Components.Panes;
using TayOs.Models;
using TayOs.Services;
using TayOs.News;
using TayOs.Mail;
using TayOs.Calendar;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using TayOs.Testing.Fakes;
using TayOs.Tasks;
using TayOs.Today;
using TayOs.Weather;
using TayOs.Provider.Noaa;
using TayOs.Provider.OpenMeteo;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class HostRegistrationTests
{
    [Fact]
    public void RegistrationsAddNothingWhenCalledAgain()
    {
        // Arrange
        var builder = NewBuilder();
        builder.AddDashboard();
        builder.AddConnectedAccounts();
        builder.TayOs.AddPlatform().AddPostgres().AddNews().AddCalendar().AddWeather().AddTasks().AddToday().AddOpenMeteo().AddNoaa().AddAgents();
        var registered = Describe(builder.Services);

        // Act
        builder.AddDashboard();
        builder.AddConnectedAccounts();
        builder.TayOs.AddAgents().AddNoaa().AddOpenMeteo().AddToday().AddTasks().AddWeather().AddCalendar().AddNews().AddPostgres().AddPlatform();

        // Assert
        Assert.Equal(registered, Describe(builder.Services));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectedAccountsDontDependOnWhenProvidersAreRegistered(bool configured)
    {
        // Arrange
        Dictionary<string, string?> settings = configured ? new()
        {
            ["GRAPH_CLIENT_ID"] = "5fbae74a-af4a-4a65-a481-941aaf461bf8",
            ["GRAPH_TENANT_ID"] = "common",
            ["GRAPH_CLIENT_SECRET"] = "synthetic-secret",
            ["GOOGLE_CLIENT_SECRET"] = "synthetic-secret",
            ["GOOGLE_CLIENT_ID"] = "synthetic.apps.googleusercontent.com",
            ["TAYOS_CONNECTED_ACCOUNTS_ORIGIN"] = "https://accounts.example.test"
        } : [];
        var before = Host.CreateEmptyApplicationBuilder(null).UseSettings(settings);
        AddBuiltInProviders(before.TayOs);
        var after = Host.CreateEmptyApplicationBuilder(null).UseSettings(settings);

        // Act
        before.AddConnectedAccounts();
        after.AddConnectedAccounts();
        AddBuiltInProviders(after.TayOs);

        // Assert
        Assert.Equal(Describe(before.Services).Order(), Describe(after.Services).Order());
        await using var first = before.Services.BuildServiceProvider();
        await using var second = after.Services.BuildServiceProvider();
        string[] schemes = configured ? ["ConnectedAccount-graph", "ConnectedAccount-google"] : [];
        Assert.Equal(schemes, (await first.GetRequiredService<IAuthenticationSchemeProvider>().GetAllSchemesAsync()).Select(s => s.Name));
        Assert.Equal(schemes, (await second.GetRequiredService<IAuthenticationSchemeProvider>().GetAllSchemesAsync()).Select(s => s.Name));
        foreach (var (provider, sourceLabel, archiveLabel) in new[]
        {
            (ConnectedAccountProviders.Graph, "Outlook", "Move to Archive"),
            (ConnectedAccountProviders.Google, "Gmail", "Archive (remove Inbox label)"),
        })
        {
            foreach (var services in new[] { first, second })
            {
                Assert.Equal(configured, services.GetKeyedService<IAccountProvider>(provider) is not null);
                var metadata = services.GetRequiredKeyedService<AccountProviderMetadata>(provider).Features;
                Assert.Equal(sourceLabel, metadata.Get<MailThreadSource>()?.Kind.Label);
                Assert.Equal(archiveLabel, metadata.Get<MailCleanupFeature>()?.Archive.Label);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectedAccountSettingsKeepTheValuesTheSchemesWereRegisteredWith(bool providersFirst)
    {
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(null).UseSettings(new Dictionary<string, string?>
        {
            ["GOOGLE_CLIENT_ID"] = "synthetic.apps.googleusercontent.com",
            ["GOOGLE_CLIENT_SECRET"] = "synthetic-secret",
            ["TAYOS_CONNECTED_ACCOUNTS_ORIGIN"] = "https://accounts.example.test"
        });

        // Act
        if (providersFirst)
            AddBuiltInProviders(builder.TayOs);
        builder.AddConnectedAccounts();
        if (!providersFirst)
            AddBuiltInProviders(builder.TayOs);
        // A later change must not make the Accounts settings disagree with the schemes registered at startup.
        builder.Configuration["TAYOS_CONNECTED_ACCOUNTS_ORIGIN"] = null;
        builder.Configuration["GRAPH_CLIENT_ID"] = "5fbae74a-af4a-4a65-a481-941aaf461bf8";
        builder.Configuration["GRAPH_TENANT_ID"] = "common";
        builder.Configuration["GRAPH_CLIENT_SECRET"] = "synthetic-secret";
        await using var services = builder.Services.BuildServiceProvider();
        var enabled = services.GetRequiredService<ConnectedAccountSettings>().Enabled;
        var schemes = await services.GetRequiredService<IAuthenticationSchemeProvider>().GetAllSchemesAsync();

        // Assert
        Assert.Equal(ConnectedAccountProviders.Google, Assert.Single(enabled).ProviderId);
        Assert.Equal(["ConnectedAccount-google"], schemes.Select(s => s.Name));
    }

    [Fact]
    public void NewsResolvesItsJobsWithoutTheDashboard()
    {
        // Arrange
        var builder = NewBuilder();
        builder.TayOs.AddPostgres().AddNews().AddPlatform();
        using var services = builder.Services.BuildServiceProvider();
        using var scope = services.CreateScope();

        // Act
        var handler = scope.ServiceProvider.GetRequiredService<IJobHandler<NewsRefreshPayload>>();

        // Assert
        Assert.NotNull(handler);
    }

    [Fact]
    public void JobsKeepASuppliedSignalsInstance()
    {
        // Arrange
        var builder = NewBuilder();
        var signals = new JobSignals();
        builder.Services.AddSingleton(signals);

        // Act
        builder.TayOs.AddJobs();

        // Assert
        Assert.Same(signals, Assert.Single(builder.Services, d => d.ServiceType == typeof(JobSignals)).ImplementationInstance);
        Assert.Contains(builder.Services, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(JobWorker));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JobsRequireAnExplicitUserOpener(bool registered)
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.TayOs.AddJobs();
        builder.Services.AddTaylorOsExecutionScopes();
        builder.Services.RemoveAll<IHostedService>();
        if (registered)
        {
            builder.Services.AddLogging().AddTayOsUserHost();
        }
        using var host = builder.Build();

        // Act
        var failure = await Record.ExceptionAsync(() => host.StartAsync());

        // Assert
        Assert.Equal(registered, failure is null);
        if (!registered)
        {
            Assert.IsType<OptionsValidationException>(failure);
        }
        else
        {
            await host.StopAsync();
        }
    }

    [Fact]
    public void PaneFailuresRecognizeUnwrappedDatabaseErrors()
    {
        // Arrange
        using var services = new ServiceCollection().AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>()
            .AddSharedPaneInputs().BuildServiceProvider();
        var failures = services.GetRequiredService<IPaneFailures>();

        // Act
        var unavailable = failures.IsSavedDataUnavailable(new DbUpdateException("Synthetic database write failure."));

        // Assert
        Assert.True(unavailable);
    }

    [Fact]
    public async Task ThePlatformAndModulesSupplyJobAdmissionRulesAndAccountSyncSchedules()
    {
        // Arrange
        await using var host = new TayOsTestHost();

        // Act
        host.Configure(os => os.AddPlatform().AddNews().AddCalendar().AddMail().AddWeather().AddTasks().AddToday().AddAgents());

        // Assert
        var registrations = host.Services.GetServices<JobRegistration>().ToArray();

        // The queue tests construct JobQueue with these rules, so they must match what the host registers.
        Assert.Equal(registrations.Length, registrations.Select(r => r.Kind).Distinct().Count());
        foreach (var expected in TestJobRegistrations.Platform)
        {
            var registered = Assert.Single(registrations, r => r.Kind == expected.Kind);
            Assert.Equal((expected.Lane, expected.Coalescing, expected.Connection, expected.Labels, expected.RecordCopilotSessions,
                    expected.ConnectionNotUsedMessage),
                (registered.Lane, registered.Coalescing, registered.Connection, registered.Labels, registered.RecordCopilotSessions,
                    registered.ConnectionNotUsedMessage));
            var confirm = new TabWorkRequest("request", "mail", "Apply", Kind: expected.Kind, PreviewJobId: Guid.NewGuid());
            Assert.Equal(expected.IdempotencyKey?.Invoke(confirm), registered.IdempotencyKey?.Invoke(confirm));
        }
        var calendarApply = Assert.Single(registrations, r => r.Kind == CalendarJobKinds.ApplyCalendarChanges);
        Assert.False(calendarApply.ReplaySafe);
        Assert.NotNull(calendarApply.IdempotencyKey);
        var agentRun = Assert.Single(registrations, r => r.Kind == new JobKind("RunAgent"));
        Assert.Equal((true, "agent-runs", JobConnection.None, JobCoalescing.None, true),
            (agentRun.ReplaySafe, agentRun.Lane, agentRun.Connection, agentRun.Coalescing, agentRun.RecordCopilotSessions));
        var agentReview = Assert.Single(registrations, r => r.Kind == new JobKind("ReviewAgentDefinition"));
        Assert.Equal((true, "agent-runs", JobConnection.None, JobCoalescing.None, false),
            (agentReview.ReplaySafe, agentReview.Lane, agentReview.Connection, agentReview.Coalescing, agentReview.RecordCopilotSessions));
        var tasksRefresh = Assert.Single(registrations, r => r.Kind == TaskJobKinds.Refresh);
        Assert.Equal((true, JobConnection.Required, JobCoalescing.SameKindAndConnection, false),
            (tasksRefresh.ReplaySafe, tasksRefresh.Connection, tasksRefresh.Coalescing, tasksRefresh.RecordCopilotSessions));
        var taskWrite = Assert.Single(registrations, r => r.Kind == TaskJobKinds.Write);
        Assert.Equal((false, JobConnection.Required, JobCoalescing.None, false),
            (taskWrite.ReplaySafe, taskWrite.Connection, taskWrite.Coalescing, taskWrite.RecordCopilotSessions));
        Assert.All(registrations.Where(r => r != calendarApply && r != agentRun && r != agentReview && r != tasksRefresh && r != taskWrite &&
                !TestJobRegistrations.Platform.Any(e => e.Kind == r.Kind)),
            r => Assert.Equal((null, JobCoalescing.None, null, JobConnection.Required, null, true),
                (r.Lane, r.Coalescing, r.IdempotencyKey, r.Connection, r.Labels, r.RecordCopilotSessions)));
        Assert.NotNull(agentRun.Progress);
        Assert.All(registrations.Where(r => r != agentRun
                && !r.Kind.IsAnyOf(CalendarJobKinds.PreviewCalendarChanges, CalendarJobKinds.ApplyCalendarChanges)),
            r => Assert.Null(r.Progress));

        Assert.Equal([(TaskJobKinds.Refresh, typeof(ITaskReadFeature)), (CalendarJobKinds.SyncCalendar, typeof(ICalendarReadFeature)),
                (MailJobKinds.SyncInbox, typeof(IInboxChangesFeature))],
            host.Services.GetServices<AccountSyncSchedule>().Select(s => (s.Kind, s.Feature)).OrderBy(s => s.Kind.Name));
    }

    [Fact]
    public void CopilotRegistersItsFactoryAlongsideOtherOptionsValidators()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddOptions<CopilotOptions>().Validate(_ => true);

        // Act
        services.AddTayOsCopilot();

        // Assert
        Assert.Contains(services, d => d.ServiceType == typeof(IAgentFactory) && d.ImplementationType == typeof(CopilotAgentFactory));
    }

    private static WebApplicationBuilder NewBuilder(Dictionary<string, string?>? settings = null)
    {
        settings = new(settings ?? []) { ["ConnectionStrings:taylordb"] = "Host=localhost;Database=unused" };
        return WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(DashboardHost).Assembly.GetName().Name,
            EnvironmentName = "Development"
        }).UseSettings(settings);
    }

    private static void AddBuiltInProviders(ITayOsBuilder tayOs) => tayOs.AddMicrosoft().AddGoogle().AddRss();

    private static string[] Describe(IServiceCollection services) =>
    [
        .. services.Select(d => $"{d.Lifetime} {d.ServiceType} {d.ServiceKey} " +
            (d.IsKeyedService
                ? d.KeyedImplementationType?.ToString() ?? d.KeyedImplementationInstance?.GetType().ToString() ?? "factory"
                : d.ImplementationType?.ToString() ?? d.ImplementationInstance?.GetType().ToString() ?? "factory"))
    ];
}
