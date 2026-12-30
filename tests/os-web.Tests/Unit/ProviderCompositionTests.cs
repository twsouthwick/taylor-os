using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Agents;
using TayOs.Components;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Data;
using TayOs.Feeds;
using TayOs.Jobs;
using TayOs.Mail;
using TayOs.Models;
using TayOs.News;
using TayOs.Papers;
using TayOs.Plugins;
using TayOs.Provider.Google;
using TayOs.Provider.Microsoft;
using TayOs.Provider.Rss;
using TayOs.ServiceDefaults;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using TayOs.Today;
using Xunit;

namespace TayOs.Tests;

/// <summary>
/// Provider and module combinations are composition decisions, so they are checked on the built host without a database.
/// The Aspire end-to-end tests start and serve the full dashboard.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ProviderCompositionTests
{
    [Fact]
    public async Task ADisabledConfiguredProviderKeepsSavedAccessDetailsWithoutOfferingReconnect()
    {
        // Arrange
        var builder = NewBuilder(new()
        {
            ["TAYOS_CONNECTED_ACCOUNTS_ORIGIN"] = "https://dashboard.example.test",
            ["GOOGLE_CLIENT_ID"] = "synthetic.apps.googleusercontent.com",
            ["GOOGLE_CLIENT_SECRET"] = "synthetic"
        });
        builder.AddDashboard();
        builder.AddConnectedAccounts();
        builder.TayOs.AddPlatform().AddPostgres().AddGoogle().AddMail();
        await using var app = builder.Build();
        using var scope = app.Services.CreateScope();
        var user = TestUsers.Features(Guid.NewGuid());
        user.Features.AddKeyed("work", new AccountProviderUnavailable("work", ConnectedAccountProviders.Google, "Work mail",
            MailAccountAccess.Read) { DisabledProviderName = "Google" });
        await new AccountsPaneInputs.Link().BindAsync(user, scope.ServiceProvider);
        var source = user.Features.Get<IAccountsPaneSource>()!;

        // Act
        var accounts = await source.ListAsync(default);

        // Assert
        var account = Assert.Single(accounts);
        Assert.Equal("Mail: read", AccountAccessText.Summary(account.Access, account.PreviousAccessAreas));
        Assert.Null(account.Provider);
        Assert.Null(account.ChangeAccessAction);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ConnectedAccountProviders.Google)]
    [InlineData(ConnectedAccountProviders.Graph)]
    [InlineData("rss")]
    public async Task TheDashboardOffersOnlyTheConfiguredProviders(string? provider)
    {
        // Arrange
        var builder = NewBuilder(new()
        {
            ["TAYOS_CONNECTED_ACCOUNTS_ORIGIN"] = "https://dashboard.example.test",
            ["GOOGLE_CLIENT_ID"] = "synthetic.apps.googleusercontent.com",
            ["GOOGLE_CLIENT_SECRET"] = "synthetic",
            ["GRAPH_CLIENT_ID"] = "5fbae74a-af4a-4a65-a481-941aaf461bf8",
            ["GRAPH_TENANT_ID"] = "common",
            ["GRAPH_CLIENT_SECRET"] = "synthetic"
        });
        builder.AddServiceDefaults();
        builder.AddDashboard();
        builder.AddConnectedAccounts();
        var tayOs = builder.TayOs.AddPlatform().AddPostgres();
        switch (provider)
        {
            case ConnectedAccountProviders.Google: tayOs.AddGoogle(); break;
            case ConnectedAccountProviders.Graph: tayOs.AddMicrosoft(); break;
            case "rss": tayOs.AddRss(); break;
        }
        tayOs.AddNews().AddCalendar().AddMail().AddToday().AddAgents();
        await using var app = builder.Build();
        using var scope = app.Services.CreateScope();
        var services = scope.ServiceProvider;
        var user = TestUsers.Features(Guid.NewGuid());

        // Act
        await new AccountsPaneInputs.Link().BindAsync(user, services);

        // Assert
        string[] expectedAccountProviders = provider is ConnectedAccountProviders.Google or ConnectedAccountProviders.Graph
            ? [provider] : [];
        var settings = services.GetRequiredService<ConnectedAccountSettings>();
        Assert.Empty(settings.Diagnostics);
        Assert.Equal(expectedAccountProviders, settings.Enabled.Select(registration => registration.ProviderId));
        var accounts = Assert.IsAssignableFrom<IAccountsPaneSource>(user.Features.Get<IAccountsPaneSource>());
        Assert.Equal(expectedAccountProviders.Select(id => $"/auth/accounts/{id}/connect"),
            accounts.EnabledProviders.Select(account => account.ConnectAction));
        Assert.Equal(provider == "rss", services.GetServices<IDbFeedStateCleanup>().Any());
        // News and the worker's dashboard jobs don't depend on which providers are installed.
        Assert.NotNull(services.GetService<IJobHandler<NewsRefreshPayload>>());
        Assert.Contains(services.GetServices<JobRegistration>(), registration => registration.Kind == JobKind.AnalyzeDashboard);
    }

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, true)]
    [InlineData(true, false, true, true)]
    [InlineData(false, true, true, true)]
    [InlineData(false, false, true, true)]
    [InlineData(true, true, true, false)]
    public async Task OnlyTheInstalledModulesContributePanesSectionsMigrationsSyncsAndAgentTools(bool mail, bool calendar,
        bool provider, bool news)
    {
        // Arrange
        var builder = NewBuilder(provider
            ? new() { ["TAYOS_CONNECTED_ACCOUNTS_ORIGIN"] = "https://dashboard.example.test" }
            : []);
        builder.AddServiceDefaults();
        builder.AddDashboard();
        builder.AddConnectedAccounts();
        var tayOs = builder.TayOs.AddPlatform().AddPostgres().AddToday();
        if (news)
            tayOs.AddNews();
        if (provider)
            ProviderStartupTests.RegisterSyncProvider(tayOs);
        if (mail)
            tayOs.AddMail();
        if (calendar)
            tayOs.AddCalendar();
        tayOs.AddAgents();

        // Act
        await using var app = builder.Build();

        // Assert
        using var scope = app.Services.CreateScope();
        var services = scope.ServiceProvider;
        var panes = services.GetServices<IPaneView>().Where(pane => pane.Group != PaneGroup.RouteOnly).Select(pane => pane.Id).ToArray();
        Assert.Equal(mail, panes.Contains("mail"));
        Assert.Equal(mail, panes.Contains("messages"));
        Assert.Equal(calendar, panes.Contains("calendar"));
        Assert.Equal(news, panes.Contains("news"));
        Assert.Contains("workstreams", panes);
        Assert.Contains("agents", panes);
        var sections = services.GetServices<ITodayPaperContributor>().Select(contributor => contributor.Section.Id).ToArray();
        Assert.Equal(news, sections.Contains("news"));
        Assert.Equal(mail, sections.Contains("mail"));
        Assert.Equal(calendar, sections.Contains("agenda"));
        var migrations = services.GetServices<IDatabaseMigration>().Select(migration => migration.Name);
        Assert.Equal(new[] { (Enabled: true, Name: "agents"), (Enabled: true, Name: "ai"), (Enabled: true, Name: "jobs"), (Enabled: news, Name: "news"), (Enabled: mail, Name: "mail"), (Enabled: calendar, Name: "calendar"), (Enabled: true, Name: "today"), (Enabled: provider, Name: SyntheticAccountModel.PluginName) }
            .Where(module => module.Enabled).Select(module => module.Name).Order(), migrations.Order());
        var syncs = services.GetServices<AccountSyncSchedule>().Select(schedule => (schedule.Kind, schedule.Feature)).ToArray();
        Assert.Equal(mail, syncs.Contains((MailJobKinds.SyncInbox, typeof(IInboxChangesFeature))));
        Assert.Equal(calendar, syncs.Contains((CalendarJobKinds.SyncCalendar, typeof(ICalendarReadFeature))));
        Assert.Equal(provider ? ["synthetic"] : [], services.GetRequiredService<ConnectedAccountSettings>().Enabled
            .Select(registration => registration.ProviderId));
        // Agent runs read mail, calendar and news only through the tools the installed modules register.
        Assert.Equal(mail, services.GetKeyedService<AgentToolRegistration>("tayos.mail") is not null);
        Assert.Equal(calendar, services.GetKeyedService<AgentToolRegistration>("tayos.calendar") is not null);
        Assert.Equal(news, services.GetKeyedService<AgentToolRegistration>("tayos.news") is not null);
    }

    private static WebApplicationBuilder NewBuilder(Dictionary<string, string?> settings)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(DashboardHost).Assembly.GetName().Name,
            EnvironmentName = Environments.Development
        }).UseSettings(new Dictionary<string, string?>(settings)
        {
            ["ConnectionStrings:taylordb"] = "Host=unused;Database=unused;Username=unused"
        });
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        return builder;
    }
}
