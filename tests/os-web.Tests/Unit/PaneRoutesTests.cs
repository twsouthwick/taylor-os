using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components;
using TayOs.Components.Panes;
using TayOs.Components.Panes.AgentRuns;
using TayOs.Components.Panes.Today;
using TayOs.Components.Panes.Weather;
using TayOs.Components.Panes.Workstreams;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class PaneRoutesTests
{
    private const string Id = "1ee95a70-e599-4e86-84bf-e2a4374fc8af";
    private readonly PaneRoutes _routes = new([new TodayPaneView(), new TasksPaneView()]);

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
    [InlineData($"agent-runs/runs/{Id}", Id)]
    [InlineData($"AGENT-RUNS/RUNS/{Id}?view=history", Id)]
    [InlineData("agent-runs", null)]
    public void MatchesAndGeneratesAgentRunLinks(string path, string? id)
    {
        var routes = new PaneRoutes([new TodayPaneView(), new AgentRunsPaneView()]);
        var destination = new PaneDestination("agent-runs", ItemId: id);
        Assert.Equal(destination, routes.Match(path));
        Assert.Equal(id is null ? "./agent-runs" : $"./agent-runs/runs/{id}", routes.Href(destination));
    }

    [Theory]
    [InlineData("agent-runs/runs")]
    [InlineData("agent-runs/runs/not-a-guid")]
    [InlineData($"agent-runs/runs/{Id}/output")]
    public void RejectsUnsupportedAgentRunShapes(string path) =>
        Assert.Null(new PaneRoutes([new AgentRunsPaneView()]).Match(path));

    [Theory]
    [InlineData("workstreams")]
    [InlineData("overview")]
    [InlineData("mail")]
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
        public Type ControlPaneType => typeof(ComponentBase);
    }
}
