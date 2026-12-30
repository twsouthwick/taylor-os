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
    private readonly PaneRoutes _routes = new([new TodayPaneView(), new TasksPaneView(), new MailPaneView()]);

    [Theory]
    [InlineData("", "today", null)]
    [InlineData("?pane=queue&accounts=connected", "today", null)]
    [InlineData("today", "today", null)]
    [InlineData("queue", "workstreams", null)]
    [InlineData($"queue/jobs/{Id}?view=recent", "workstreams", Id)]
    public void MatchesAndGeneratesCanonicalAppRelativeLinks(string path, string pane, string? id)
    {
        var destination = new PaneDestination(pane, ItemId: id);
        Assert.Equal(destination, _routes.Match(path));
        Assert.Equal(id is null ? pane == "today" ? "/app/today" : "/app/queue" : $"/app/queue/jobs/{id}",
            new Uri(new Uri("https://taylor.example/app/"), _routes.Href(destination)!).AbsolutePath);
    }

    [Theory]
    [InlineData("18c2f0a9b3e4d5f6", "18c2f0a9b3e4d5f6")]
    [InlineData("AAMkAGI2TG93AAA=/x+y==", "AAMkAGI2TG93AAA=/x+y==")]
    [InlineData("<CAF=synthetic@mail.example>", "<CAF=synthetic@mail.example>")]
    public void MailMessageKeysRoundTripProviderIdsAsOneOpaqueSegment(string messageId, string expectedId)
    {
        const string Alias = "0f6b1c2d3e4f40a1b2c3d4e5f6a7b8c9";
        var destination = PaneDestination.MailMessage(Alias, messageId);
        var href = _routes.Href(destination)!;
        var segments = href.Split('/');
        Assert.Equal([".", "mail", "accounts", Alias, "messages"], segments[..5]);
        Assert.Equal(6, segments.Length);
        Assert.DoesNotContain(messageId, href);
        Assert.Equal(PaneDestination.MailMessage(Alias, expectedId), _routes.Match(href[2..]));

        // The same provider ID in another mailbox has its own path.
        Assert.NotEqual(href, _routes.Href(PaneDestination.MailMessage("another", messageId)));
    }

    [Theory]
    [InlineData("sample:test-provider", "./mail/accounts/~c2FtcGxlOnRlc3QtcHJvdmlkZXI/messages/")]
    [InlineData("~home", "./mail/accounts/~fmhvbWU/messages/")]
    [InlineData("gmail-1", "./mail/accounts/gmail-1/messages/")]
    public void MailMessageLinksEncodeAliasesThatArentRouteSafe(string alias, string prefix)
    {
        var destination = PaneDestination.MailMessage(alias, "m1");
        var href = _routes.Href(destination)!;
        Assert.StartsWith(prefix, href);
        Assert.Equal(destination, _routes.Match(href[2..]));

        var triage = PaneDestination.MailAnalysisMessage(alias, "m1");
        Assert.Equal(triage, _routes.Match(_routes.Href(triage)![2..]));
        var briefing = PaneDestination.MailBriefing(alias);
        Assert.Equal(briefing, _routes.Match(_routes.Href(briefing)![2..]));
    }

    [Theory]
    [InlineData("mail/accounts/~Z21haWwtMQ/messages/bTE")]
    [InlineData("mail/accounts/~/messages/bTE")]
    [InlineData("mail/accounts/~c2FtcGxl=/messages/bTE")]
    [InlineData("mail/accounts/~_w/messages/bTE")]
    public void RejectsNonCanonicalEncodedAliases(string path) => Assert.Null(_routes.Match(path));

    [Fact]
    public void MailViewsWithoutAMessageOpenTheirTab()
    {
        Assert.Equal("./mail", _routes.Href(new PaneDestination("mail")));
        Assert.Equal(new PaneDestination("mail"), _routes.Match("mail"));
        Assert.Equal("./mail/analysis", _routes.Href(PaneDestination.MailNeedsYou()));
        Assert.Equal(PaneDestination.MailNeedsYou(), _routes.Match("mail/analysis"));
        Assert.Null(_routes.Match("mail/inbox"));
    }

    [Fact]
    public void ConnectionsAndPagesHaveTheirOwnDestinationsAndKeepTheirEarlierLinks()
    {
        var routes = new PaneRoutes([new TayOs.Components.Panes.Settings.ConnectionsPaneView(), new PagesPaneView(), new SettingsPaneView()]);

        Assert.Equal(new PaneDestination("settings"), routes.Match("settings"));
        Assert.Equal("./settings", routes.LandingHref("settings"));
        Assert.Equal(ConnectionRoutes.List, routes.Match("connections"));
        Assert.Equal("./connections", routes.LandingHref(ConnectionRoutes.PaneId));
        Assert.Equal(PagesPaneView.Destination, routes.Match("pages"));
        Assert.Equal("./pages", routes.LandingHref(PagesPaneView.PaneId));
        Assert.Equal("./pages", routes.Href(PagesPaneView.Destination));

        Assert.Equal(PagesPaneView.Destination, routes.Match("settings/pages?source=bookmark"));
        Assert.Equal(ConnectionRoutes.List, routes.Match("settings/connections"));
        Assert.Equal(ConnectionRoutes.Item("accounts", "work"), routes.Match("settings/connections/accounts/work?accounts=connected"));
        Assert.Equal("./connections/accounts/work", routes.Href(ConnectionRoutes.Item("accounts", "work")));
        Assert.Equal(ConnectionRoutes.List, routes.Match("manage"));
        Assert.Equal(ConnectionRoutes.List, routes.Match("manage?accounts=connected"));
        Assert.Null(routes.Match("manage/connections"));
        Assert.Null(routes.Match("manage/pages"));
        Assert.Null(routes.Match("pages/connections/accounts"));
        Assert.Equal(PagesPaneView.Page("work-day"), routes.Match("pages/work-day"));
    }

    [Fact]
    public void ARouteAtAnotherSegmentOnlyMatchesAndReservesThatPath()
    {
        var routes = new PaneRoutes([new TayOs.Components.Panes.Settings.ConnectionsPaneView(), new SettingsPaneView()]);

        Assert.Throws<InvalidOperationException>(() => routes.ValidateReservedRoute(["manage"]));
        Assert.Throws<InvalidOperationException>(() => routes.ValidateReservedRoute(["settings", "connections"]));
        routes.ValidateReservedRoute(["manage", "connections"]);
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
        var routes = new PaneRoutes([new TodayPaneView(), new SettingsPaneView(), new TayOs.Components.Panes.Settings.ConnectionsPaneView(),
            new MailPaneView()]);
        var add = AccountSetupLinks.Destination;
        Assert.Equal(ConnectionRoutes.Add("accounts"), add);
        Assert.Equal(add, routes.Match("settings/connections/accounts/add?intent=mail"));
        Assert.Equal("./connections/accounts/add", routes.Href(add));
        Assert.Equal(ConnectionRoutes.Group("accounts"), AccountSetupLinks.AccountsDestination);
        Assert.Equal("./connections/accounts", routes.Href(AccountSetupLinks.AccountsDestination));
        Assert.Null(routes.Match("accounts"));
        Assert.Null(routes.Match("accounts/add"));
        Assert.Null(routes.Match("settings/accounts"));
        Assert.Null(routes.Match("settings/accounts/add"));
        Assert.Null(routes.Match("settings/connections/accounts/work/remove"));
        Assert.Null(routes.Match("connections/accounts/work/remove"));
        Assert.Equal(back, AccountSetupContext.Read(routes, "mail", returnTo).BackLink);
    }

    [Theory]
    [InlineData("gmail-1", "./mail/analysis/briefing/accounts/gmail-1")]
    [InlineData(null, "./mail/analysis/briefing")]
    public void BriefingLinksOpenUnderAnalysisAndKeepTheirMailbox(string? mailbox, string href)
    {
        Assert.Equal(href, _routes.Href(PaneDestination.MailBriefing(mailbox)));
        Assert.Equal(PaneDestination.MailBriefing(mailbox), _routes.Match(href[2..]));
        Assert.Null(_routes.Match("mail/analysis/other"));
    }

    [Fact]
    public void ATriageMessageLinkOpensTheSameMessageUnderAnalysis()
    {
        const string Alias = "0f6b1c2d3e4f40a1b2c3d4e5f6a7b8c9";
        var plain = _routes.Href(PaneDestination.MailMessage(Alias, "AAMk=/x+y"))!;
        var triage = _routes.Href(PaneDestination.MailAnalysisMessage(Alias, "AAMk=/x+y"))!;

        Assert.Equal(plain.Replace("./mail/", "./mail/analysis/", StringComparison.Ordinal), triage);
        Assert.Equal(PaneDestination.MailAnalysisMessage(Alias, "AAMk=/x+y"), _routes.Match(triage[2..]));
        Assert.Equal(PaneDestination.MailMessage(Alias, "AAMk=/x+y"), _routes.Match(plain[2..]));
    }

    [Theory]
    [InlineData("agents", null, null, "./agents")]
    [InlineData("agents/runs", "runs", null, "./agents/runs")]
    [InlineData($"AGENTS/RUNS/{Id}?view=history", "runs", Id, $"./agents/runs/{Id}")]
    [InlineData("agents/sessions", "sessions", null, "./agents/sessions")]
    [InlineData($"agents/sessions/{Id}", "sessions", Id, $"./agents/sessions/{Id}")]
    [InlineData("agents/my-agents", "my-agents", null, "./agents/my-agents")]
    [InlineData("agents/my-agents/built-in", "my-agents", "built-in", "./agents/my-agents/built-in")]
    [InlineData("agents/schedules", "schedules", null, "./agents/schedules")]
    public void AgentLinksMatchCanonicalDestinationsAndGenerateOnlyCanonicalPaths(string path, string? section, string? id, string href)
    {
        var routes = new PaneRoutes([new TodayPaneView(), new AgentsPaneView()]);
        var destination = new PaneDestination("agents", section, ItemId: id);
        Assert.Equal(destination, routes.Match(path));
        Assert.Equal(href, routes.Href(destination));
        Assert.Equal(destination, routes.Match(href[2..]));
    }

    [Theory]
    [InlineData("agents/runs/not-a-guid")]
    [InlineData($"agents/runs/{Id}/output")]
    public void RejectsUnsupportedAgentRunShapes(string path) =>
        Assert.Null(new PaneRoutes([new AgentsPaneView()]).Match(path));

    [Fact]
    public void AgentRunNodeLinksContainOnlyTheRunIdAndNodeOrdinal()
    {
        var routes = new PaneRoutes([new AgentsPaneView()]);
        var destination = AgentsPaneView.RunNode(Guid.Parse(Id), 2);
        var path = $"agents/runs/{Id}/nodes/2";
        Assert.Equal($"./{path}", routes.Href(destination));
        Assert.Equal(destination, routes.Match(path));
        Assert.Null(routes.Match($"agents/runs/{Id}/nodes/02"));
    }

    [Theory]
    [InlineData("workstreams")]
    [InlineData("overview")]
    [InlineData("mail/accounts/gmail-1/messages")]
    [InlineData("mail/accounts/gmail-1/messages/YWJj=")]
    [InlineData("mail/accounts/gmail-1/messages/YWJ")]
    [InlineData("mail/accounts/gmail-1/messages/_w")]
    [InlineData("mail/messages/YWJj")]
    [InlineData("today/paper")]
    [InlineData("settings")]
    [InlineData("queue/jobs")]
    [InlineData("queue/jobs/not-a-guid")]
    [InlineData($"queue/jobs/{Id}/extra")]
    [InlineData("queue/jobs/%2e%2e")]
    [InlineData("/queue")]
    public void RejectsUnregisteredPanesAndUnsupportedShapes(string path) => Assert.Null(_routes.Match(path));

    [Theory]
    [InlineData("weather", null)]
    [InlineData("weather/places/5128581", "5128581")]
    [InlineData("weather/places/0", "0")]
    [InlineData("weather/places/05128581", null)]
    [InlineData("weather/places/-1", null)]
    [InlineData("weather/places/45.52,-122.68", null)]
    [InlineData("weather/places/Portland", null)]
    [InlineData("weather/places/99999999999999999999", null)]
    public void WeatherPlaceLinksUseOnlyTheCanonicalSavedPlaceId(string path, string? id)
    {
        var routes = new PaneRoutes([new WeatherPaneView()]);
        var destination = routes.Match(path);
        if (id is null && path != "weather")
        {
            Assert.Null(destination);
            return;
        }

        Assert.Equal(new PaneDestination(WeatherPaneView.PaneId, ItemId: id), destination);
        Assert.Equal($"./{path}", routes.Href(destination!));
    }

    [Fact]
    public void RejectsDuplicateCanonicalSegmentsAndOverlappingDetailTemplates()
    {
        Assert.Throws<ArgumentException>(() => new PaneRoutes([new TasksPaneView(), new FixtureView("QUEUE")]));
        var first = new PaneDetailRoute("jobs/{name}", Name);
        var second = new PaneDetailRoute("{name}/latest", Name);
        Assert.Throws<InvalidOperationException>(() => new PaneRoutes([new FixtureView("fixture", first, second)]));
        Assert.Null(_routes.Href(PaneDestination.WorkstreamJob("not-a-guid")));
    }

    [Fact]
    public async Task MappedHostRoutesReserveTheirShapeWithoutReservingTheWholePane()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(new PaneRoutes([new TasksPaneView()]));
        await using var app = builder.Build();
        app.MapGet("/queue/export/{id:guid}", () => Results.Ok());
        DashboardRegistration.ValidatePaneRoutes(app);

        app.MapGet("/queue/jobs/{id:guid}", () => Results.Ok());
        Assert.Throws<InvalidOperationException>(() => DashboardRegistration.ValidatePaneRoutes(app));
    }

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
