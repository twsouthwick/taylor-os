using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Settings;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.Agents;
using TayOs.Components.Panes.Mail;
using TayOs.Components.Panes.Today;
using TayOs.Components.Panes.Weather;
using TayOs.Components.Panes.Workstreams;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class PaneRoutesTests
{
    private const string Id = "1ee95a70-e599-4e86-84bf-e2a4374fc8af";
    private const string Alias = "0f6b1c2d3e4f40a1b2c3d4e5f6a7b8c9";
    private readonly PaneRoutes _routes = new([new TodayPaneView(), new TasksPaneView(), new MailPaneView()]);

    [Theory]
    [InlineData("", "today", null)]
    [InlineData("?pane=queue&accounts=connected", "today", null)]
    [InlineData("today", "today", null)]
    [InlineData("queue", "workstreams", null)]
    [InlineData($"queue/jobs/{Id}?view=recent", "workstreams", Id)]
    public void PanePathsMatchTheirCanonicalDestination(string path, string pane, string? id)
    {
        // Arrange
        var destination = new PaneDestination(pane, ItemId: id);

        // Act
        var matched = _routes.Match(path);

        // Assert
        Assert.Equal(destination, matched);
    }

    [Theory]
    [InlineData("today", null, "/app/today")]
    [InlineData("workstreams", null, "/app/queue")]
    [InlineData("workstreams", Id, $"/app/queue/jobs/{Id}")]
    public void PaneDestinationsGenerateCanonicalAppRelativeLinks(string pane, string? id, string path)
    {
        // Arrange
        var destination = new PaneDestination(pane, ItemId: id);

        // Act
        var href = _routes.Href(destination)!;

        // Assert
        Assert.Equal(path, new Uri(new Uri("https://taylor.example/app/"), href).AbsolutePath);
    }

    [Theory]
    [InlineData("18c2f0a9b3e4d5f6")]
    [InlineData("AAMkAGI2TG93AAA=/x+y==")]
    [InlineData("<CAF=synthetic@mail.example>")]
    public void MailMessageLinksKeepProviderIdsInOneOpaqueSegment(string messageId)
    {
        // Arrange
        var destination = PaneDestination.MailMessage(Alias, messageId);

        // Act
        var href = _routes.Href(destination)!;

        // Assert
        var segments = href.Split('/');
        Assert.Equal([".", "mail", "accounts", Alias, "messages"], segments[..5]);
        Assert.Equal(6, segments.Length);
        Assert.DoesNotContain(messageId, href);
    }

    [Theory]
    [InlineData("18c2f0a9b3e4d5f6")]
    [InlineData("AAMkAGI2TG93AAA=/x+y==")]
    [InlineData("<CAF=synthetic@mail.example>")]
    public void TheSameProviderIdInAnotherMailboxHasItsOwnPath(string messageId)
    {
        // Arrange
        var href = _routes.Href(PaneDestination.MailMessage(Alias, messageId));

        // Act
        var other = _routes.Href(PaneDestination.MailMessage("another", messageId));

        // Assert
        Assert.NotEqual(href, other);
    }

    public static TheoryData<PaneDestination> MailDestinations()
    {
        var destinations = new TheoryData<PaneDestination>
        {
            PaneDestination.MailMessage(Alias, "18c2f0a9b3e4d5f6"),
            PaneDestination.MailMessage(Alias, "AAMkAGI2TG93AAA=/x+y=="),
            PaneDestination.MailMessage(Alias, "<CAF=synthetic@mail.example>"),
            PaneDestination.MailMessage(Alias, "AAMk=/x+y"),
            PaneDestination.MailAnalysisMessage(Alias, "AAMk=/x+y"),
            PaneDestination.MailBriefing("gmail-1"),
            PaneDestination.MailBriefing(null),
        };
        foreach (var alias in new[] { "sample:test-provider", "~home", "gmail-1" })
        {
            destinations.Add(PaneDestination.MailMessage(alias, "m1"));
            destinations.Add(PaneDestination.MailAnalysisMessage(alias, "m1"));
            destinations.Add(PaneDestination.MailBriefing(alias));
        }

        return destinations;
    }

    [Theory]
    [MemberData(nameof(MailDestinations))]
    public void MailLinksMatchTheDestinationTheyWereGeneratedFrom(PaneDestination destination)
    {
        // Arrange
        var href = _routes.Href(destination)!;

        // Act
        var matched = _routes.Match(href[2..]);

        // Assert
        Assert.Equal(destination, matched);
    }

    [Theory]
    [InlineData("sample:test-provider", "./mail/accounts/~c2FtcGxlOnRlc3QtcHJvdmlkZXI/messages/")]
    [InlineData("~home", "./mail/accounts/~fmhvbWU/messages/")]
    [InlineData("gmail-1", "./mail/accounts/gmail-1/messages/")]
    public void MailMessageLinksEncodeAliasesThatArentRouteSafe(string alias, string prefix)
    {
        // Arrange
        var destination = PaneDestination.MailMessage(alias, "m1");

        // Act
        var href = _routes.Href(destination)!;

        // Assert
        Assert.StartsWith(prefix, href);
    }

    [Theory]
    [InlineData("mail/accounts/~Z21haWwtMQ/messages/bTE")]
    [InlineData("mail/accounts/~/messages/bTE")]
    [InlineData("mail/accounts/~c2FtcGxl=/messages/bTE")]
    [InlineData("mail/accounts/~_w/messages/bTE")]
    public void RejectsNonCanonicalEncodedAliases(string path)
    {
        // Arrange

        // Act
        var matched = _routes.Match(path);

        // Assert
        Assert.Null(matched);
    }

    public static TheoryData<string, PaneDestination?> MailViewPaths => new()
    {
        { "mail", new PaneDestination("mail") },
        { "mail/analysis", PaneDestination.MailNeedsYou() },
        { "mail/inbox", null },
    };

    [Theory]
    [MemberData(nameof(MailViewPaths))]
    public void MailViewsWithoutAMessageOpenTheirTab(string path, PaneDestination? expected)
    {
        // Arrange

        // Act
        var matched = _routes.Match(path);

        // Assert
        Assert.Equal(expected, matched);
    }

    public static TheoryData<PaneDestination, string> MailViewLinks => new()
    {
        { new PaneDestination("mail"), "./mail" },
        { PaneDestination.MailNeedsYou(), "./mail/analysis" },
    };

    [Theory]
    [MemberData(nameof(MailViewLinks))]
    public void MailViewsWithoutAMessageLinkToTheirTab(PaneDestination destination, string expected)
    {
        // Arrange

        // Act
        var href = _routes.Href(destination);

        // Assert
        Assert.Equal(expected, href);
    }

    public static TheoryData<string, PaneDestination?> ConnectionsAndPagesPaths => new()
    {
        { "settings", new PaneDestination("settings") },
        { "connections", ConnectionRoutes.List },
        { "pages", PagesPaneView.Destination },
        { "settings/pages?source=bookmark", PagesPaneView.Destination },
        { "settings/connections", ConnectionRoutes.List },
        { "settings/connections/accounts/work?accounts=connected", ConnectionRoutes.Item("accounts", "work") },
        { "manage", ConnectionRoutes.List },
        { "manage?accounts=connected", ConnectionRoutes.List },
        { "manage/connections", null },
        { "manage/pages", null },
        { "pages/connections/accounts", null },
        { "pages/work-day", PagesPaneView.Page("work-day") },
    };

    [Theory]
    [MemberData(nameof(ConnectionsAndPagesPaths))]
    public void ConnectionsAndPagesHaveTheirOwnDestinationsAndKeepTheirEarlierLinks(string path, PaneDestination? expected)
    {
        // Arrange
        var routes = ConnectionsAndPagesRoutes();

        // Act
        var matched = routes.Match(path);

        // Assert
        Assert.Equal(expected, matched);
    }

    [Theory]
    [InlineData("settings", "./settings")]
    [InlineData(ConnectionRoutes.PaneId, "./connections")]
    [InlineData(PagesPaneView.PaneId, "./pages")]
    public void ConnectionsAndPagesLandOnTheirOwnPath(string paneId, string expected)
    {
        // Arrange
        var routes = ConnectionsAndPagesRoutes();

        // Act
        var href = routes.LandingHref(paneId);

        // Assert
        Assert.Equal(expected, href);
    }

    public static TheoryData<PaneDestination, string> ConnectionsAndPagesLinks => new()
    {
        { PagesPaneView.Destination, "./pages" },
        { ConnectionRoutes.Item("accounts", "work"), "./connections/accounts/work" },
    };

    [Theory]
    [MemberData(nameof(ConnectionsAndPagesLinks))]
    public void ConnectionsAndPagesLinksUseTheirOwnPath(PaneDestination destination, string expected)
    {
        // Arrange
        var routes = ConnectionsAndPagesRoutes();

        // Act
        var href = routes.Href(destination);

        // Assert
        Assert.Equal(expected, href);
    }

    [Theory]
    [InlineData("manage", true)]
    [InlineData("settings/connections", true)]
    [InlineData("manage/connections", false)]
    public void ARouteAtAnotherSegmentOnlyMatchesAndReservesThatPath(string path, bool reserved)
    {
        // Arrange
        var routes = new PaneRoutes([new TayOs.Components.Panes.Settings.ConnectionsPaneView(), new SettingsPaneView()]);

        // Act
        var failure = Record.Exception(() => routes.ValidateReservedRoute(path.Split('/')));

        // Assert
        Assert.Equal(reserved ? typeof(InvalidOperationException) : null, failure?.GetType());
    }

    [Theory]
    [InlineData("", "./#dashboard-heading")]
    [InlineData("mail/analysis", "./mail/analysis#dashboard-heading")]
    [InlineData("settings", "./settings#dashboard-heading")]
    [InlineData("settings/connections/accounts", "./connections/accounts#dashboard-heading")]
    [InlineData("settings/connections/accounts/add", "./connections#dashboard-heading")]
    [InlineData("settings/accounts", "./connections#dashboard-heading")]
    [InlineData("//outside.test", "./connections#dashboard-heading")]
    [InlineData("mail/%2f%2foutside.test", "./connections#dashboard-heading")]
    [InlineData("mail?returnTo=//outside.test", "./connections#dashboard-heading")]
    public void AccountSetupIsDistinctFromAccountsAndOnlyReturnsToKnownPanePaths(string returnTo, string back)
    {
        // Arrange
        var routes = AccountSetupRoutes();

        // Act
        var context = AccountSetupContext.Read(routes, "mail", returnTo);

        // Assert
        Assert.Equal(back, context.BackLink);
    }

    public static TheoryData<string, PaneDestination?> AccountSetupPaths => new()
    {
        { "settings/connections/accounts/add?intent=mail", AccountSetupLinks.Destination },
        { "accounts", null },
        { "accounts/add", null },
        { "settings/accounts", null },
        { "settings/accounts/add", null },
        { "settings/connections/accounts/work/remove", null },
        { "connections/accounts/work/remove", null },
    };

    [Theory]
    [MemberData(nameof(AccountSetupPaths))]
    public void AccountSetupPathsMatchOnlyUnderConnections(string path, PaneDestination? expected)
    {
        // Arrange
        var routes = AccountSetupRoutes();

        // Act
        var matched = routes.Match(path);

        // Assert
        Assert.Equal(expected, matched);
    }

    public static TheoryData<PaneDestination, PaneDestination, string> AccountSetupDestinations => new()
    {
        { AccountSetupLinks.Destination, ConnectionRoutes.Add("accounts"), "./connections/accounts/add" },
        { AccountSetupLinks.AccountsDestination, ConnectionRoutes.Group("accounts"), "./connections/accounts" },
    };

    [Theory]
    [MemberData(nameof(AccountSetupDestinations))]
    public void AccountSetupLinksOpenTheConnectionsAccountsGroup(PaneDestination destination, PaneDestination expected, string path)
    {
        // Arrange
        var routes = AccountSetupRoutes();

        // Act
        var href = routes.Href(destination);

        // Assert
        Assert.Equal(expected, destination);
        Assert.Equal(path, href);
    }

    [Theory]
    [InlineData("gmail-1", "./mail/analysis/briefing/accounts/gmail-1")]
    [InlineData(null, "./mail/analysis/briefing")]
    public void BriefingLinksOpenUnderAnalysisAndKeepTheirMailbox(string? mailbox, string href)
    {
        // Arrange
        var destination = PaneDestination.MailBriefing(mailbox);

        // Act
        var generated = _routes.Href(destination);

        // Assert
        Assert.Equal(href, generated);
    }

    [Fact]
    public void ATriageMessageLinkOpensTheSameMessageUnderAnalysis()
    {
        // Arrange
        var plain = _routes.Href(PaneDestination.MailMessage(Alias, "AAMk=/x+y"))!;

        // Act
        var triage = _routes.Href(PaneDestination.MailAnalysisMessage(Alias, "AAMk=/x+y"))!;

        // Assert
        Assert.Equal(plain.Replace("./mail/", "./mail/analysis/", StringComparison.Ordinal), triage);
    }

    [Theory]
    [InlineData("agents", null, null)]
    [InlineData("agents/runs", "runs", null)]
    [InlineData($"AGENTS/RUNS/{Id}?view=history", "runs", Id)]
    [InlineData($"agents/runs/{Id}", "runs", Id)]
    [InlineData("agents/sessions", "sessions", null)]
    [InlineData($"agents/sessions/{Id}", "sessions", Id)]
    [InlineData("agents/my-agents", "my-agents", null)]
    [InlineData("agents/my-agents/built-in", "my-agents", "built-in")]
    [InlineData("agents/schedules", "schedules", null)]
    public void AgentLinksMatchCanonicalDestinations(string path, string? section, string? id)
    {
        // Arrange
        var routes = new PaneRoutes([new TodayPaneView(), new AgentsPaneView()]);

        // Act
        var matched = routes.Match(path);

        // Assert
        Assert.Equal(new PaneDestination("agents", section, ItemId: id), matched);
    }

    [Theory]
    [InlineData(null, null, "./agents")]
    [InlineData("runs", null, "./agents/runs")]
    [InlineData("runs", Id, $"./agents/runs/{Id}")]
    [InlineData("sessions", null, "./agents/sessions")]
    [InlineData("sessions", Id, $"./agents/sessions/{Id}")]
    [InlineData("my-agents", null, "./agents/my-agents")]
    [InlineData("my-agents", "built-in", "./agents/my-agents/built-in")]
    [InlineData("schedules", null, "./agents/schedules")]
    public void AgentDestinationsGenerateOnlyCanonicalPaths(string? section, string? id, string href)
    {
        // Arrange
        var routes = new PaneRoutes([new TodayPaneView(), new AgentsPaneView()]);

        // Act
        var generated = routes.Href(new PaneDestination("agents", section, ItemId: id));

        // Assert
        Assert.Equal(href, generated);
    }

    [Theory]
    [InlineData("agents/runs/not-a-guid")]
    [InlineData($"agents/runs/{Id}/output")]
    [InlineData($"agents/runs/{Id}/nodes/02")]
    public void RejectsUnsupportedAgentRunShapes(string path)
    {
        // Arrange
        var routes = new PaneRoutes([new AgentsPaneView()]);

        // Act
        var matched = routes.Match(path);

        // Assert
        Assert.Null(matched);
    }

    [Fact]
    public void AgentRunNodeLinksContainOnlyTheRunIdAndNodeOrdinal()
    {
        // Arrange
        var routes = new PaneRoutes([new AgentsPaneView()]);

        // Act
        var href = routes.Href(AgentsPaneView.RunNode(Guid.Parse(Id), 2));

        // Assert
        Assert.Equal($"./agents/runs/{Id}/nodes/2", href);
    }

    [Fact]
    public void AnAgentRunNodePathMatchesTheRunNode()
    {
        // Arrange
        var routes = new PaneRoutes([new AgentsPaneView()]);

        // Act
        var matched = routes.Match($"agents/runs/{Id}/nodes/2");

        // Assert
        Assert.Equal(AgentsPaneView.RunNode(Guid.Parse(Id), 2), matched);
    }

    [Theory]
    [InlineData("workstreams")]
    [InlineData("overview")]
    [InlineData("mail/accounts/gmail-1/messages")]
    [InlineData("mail/accounts/gmail-1/messages/YWJj=")]
    [InlineData("mail/accounts/gmail-1/messages/YWJ")]
    [InlineData("mail/accounts/gmail-1/messages/_w")]
    [InlineData("mail/messages/YWJj")]
    [InlineData("mail/analysis/other")]
    [InlineData("today/paper")]
    [InlineData("settings")]
    [InlineData("queue/jobs")]
    [InlineData("queue/jobs/not-a-guid")]
    [InlineData($"queue/jobs/{Id}/extra")]
    [InlineData("queue/jobs/%2e%2e")]
    [InlineData("/queue")]
    public void RejectsUnregisteredPanesAndUnsupportedShapes(string path)
    {
        // Arrange

        // Act
        var matched = _routes.Match(path);

        // Assert
        Assert.Null(matched);
    }

    [Theory]
    [InlineData("weather", null)]
    [InlineData("weather/places/5128581", "5128581")]
    [InlineData("weather/places/0", "0")]
    public void WeatherPlaceLinksUseOnlyTheCanonicalSavedPlaceId(string path, string? id)
    {
        // Arrange
        var routes = new PaneRoutes([new WeatherPaneView()]);

        // Act
        var matched = routes.Match(path);

        // Assert
        Assert.Equal(new PaneDestination(WeatherPaneView.PaneId, ItemId: id), matched);
    }

    [Theory]
    [InlineData(null, "./weather")]
    [InlineData("5128581", "./weather/places/5128581")]
    [InlineData("0", "./weather/places/0")]
    public void WeatherPlaceDestinationsLinkToTheirCanonicalPath(string? id, string path)
    {
        // Arrange
        var routes = new PaneRoutes([new WeatherPaneView()]);

        // Act
        var href = routes.Href(new PaneDestination(WeatherPaneView.PaneId, ItemId: id));

        // Assert
        Assert.Equal(path, href);
    }

    [Theory]
    [InlineData("weather/places/05128581")]
    [InlineData("weather/places/-1")]
    [InlineData("weather/places/45.52,-122.68")]
    [InlineData("weather/places/Portland")]
    [InlineData("weather/places/99999999999999999999")]
    public void RejectsNonCanonicalWeatherPlaceIds(string path)
    {
        // Arrange
        var routes = new PaneRoutes([new WeatherPaneView()]);

        // Act
        var matched = routes.Match(path);

        // Assert
        Assert.Null(matched);
    }

    [Fact]
    public void RejectsDuplicateCanonicalSegments()
    {
        // Arrange
        IPaneView[] views = [new TasksPaneView(), new FixtureView("QUEUE")];

        // Act & Assert
        Assert.Throws<ArgumentException>(() => new PaneRoutes(views));
    }

    [Fact]
    public void RejectsOverlappingDetailTemplates()
    {
        // Arrange
        var view = new FixtureView("fixture", new PaneDetailRoute("jobs/{name}", Name), new PaneDetailRoute("{name}/latest", Name));

        // Act & Assert
        Assert.Throws<InvalidOperationException>(() => new PaneRoutes([view]));
    }

    [Fact]
    public void AJobWithoutAGuidIdHasNoLink()
    {
        // Arrange
        var destination = PaneDestination.WorkstreamJob("not-a-guid");

        // Act
        var href = _routes.Href(destination);

        // Assert
        Assert.Null(href);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MappedHostRoutesReserveTheirShapeWithoutReservingTheWholePane(bool mapJobRoute)
    {
        // Arrange
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(new PaneRoutes([new TasksPaneView()]));
        await using var app = builder.Build();
        app.MapGet("/queue/export/{id:guid}", () => Results.Ok());
        if (mapJobRoute)
        {
            app.MapGet("/queue/jobs/{id:guid}", () => Results.Ok());
        }

        // Act
        var failure = Record.Exception(() => DashboardRegistration.ValidatePaneRoutes(app));

        // Assert
        Assert.Equal(mapJobRoute ? typeof(InvalidOperationException) : null, failure?.GetType());
    }

    private static PaneRoutes ConnectionsAndPagesRoutes() =>
        new([new TayOs.Components.Panes.Settings.ConnectionsPaneView(), new PagesPaneView(), new SettingsPaneView()]);

    private static PaneRoutes AccountSetupRoutes() =>
        new([new TodayPaneView(), new SettingsPaneView(), new TayOs.Components.Panes.Settings.ConnectionsPaneView(), new MailPaneView()]);

    private static PaneRouteParameter Name => PaneRouteParameter.Create<string>("name",
        (string segment, out string value) => { value = segment; return true; },
        (destination, name) => destination with { ItemId = name }, destination => destination.ItemId);

    private sealed class FixtureView(string segment, params PaneDetailRoute[] details) : IPaneView
    {
        public string Id => "fixture";
        public string Title => "Fixture";
        public string Icon => "";
        public string RouteSegment => segment;
        public IReadOnlyList<PaneDetailRoute> DetailRoutes => details;
        public RenderFragment<PaneViewContext> Content => _ => _ => { };
    }
}
