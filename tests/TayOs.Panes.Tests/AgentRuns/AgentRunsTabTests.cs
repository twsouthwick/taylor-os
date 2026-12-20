using Bunit;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.AgentRuns;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.AgentRuns;

[Trait("Category", "Unit")]
public sealed class AgentRunsTabTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ShowsFailureSeparatelyFromLastSuccessAndOnlyLinksSafeAttribution()
    {
        var latest = Run(WorkItemStatus.Failed) with { Message = "Check the source permissions." };
        var sources = new[]
        {
            new AgentRunSource("Example", "https://example.test/article"),
            new AgentRunSource("<img src=bad>", "javascript:alert(1)"),
            new AgentRunSource("Credential-bearing link", "https://user:secret@example.test/"),
            new AgentRunSource("Relative link", "/account/delete")
        };
        var source = Substitute.For<IAgentRunsPaneSource>();
        source.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([latest], 50));
        source.ListAsync(50, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        source.ReadAsync(latest.Id, Arg.Any<CancellationToken>()).Returns(
            new AgentRunDetail(latest, null, new("v1", Now.AddDays(-1), "<script>result</script> [unsafe](javascript:alert(1))", sources)));
        var owner = Guid.NewGuid();
        await using var ui = CreateContext(source, owner, out _);
        var tab = Render(ui, owner);

        var row = tab.Find("[data-run-id]");
        Assert.Contains("Scheduled", row.TextContent);
        Assert.Contains("v2", row.TextContent);
        row.Click();
        var detail = tab.Find(".pane-layout__detail");
        Assert.Contains("Check the source permissions.", detail.TextContent);
        Assert.Contains("Revision v1", detail.QuerySelector("section[aria-label='Last successful result']")!.TextContent);
        Assert.Contains("<script>result</script>", detail.QuerySelector(".run-output")!.TextContent);
        Assert.Empty(detail.QuerySelectorAll("img, script"));
        var link = Assert.Single(detail.QuerySelectorAll("a"));
        Assert.Equal("https://example.test/article", link.GetAttribute("href"));
        Assert.Equal("noopener noreferrer", link.GetAttribute("rel"));
        Assert.Contains("<img src=bad>", detail.TextContent);
        Assert.Equal(4, detail.QuerySelectorAll("dl time").Length);

        tab.Find(".run-paging button").Click();
        Assert.Empty(tab.FindAll("[data-run-id]"));
        tab.Find(".run-paging button").Click();
        Assert.Equal(latest.Id.ToString(), tab.Find("[data-run-id]").GetAttribute("data-run-id"));
    }

    [Fact]
    public async Task ChangesFromTheOwnerRefreshTheSelectedRunThroughCancellation()
    {
        var owner = Guid.NewGuid();
        var current = Run(WorkItemStatus.Queued) with { StartedAt = null, CompletedAt = null };
        var id = current.Id;
        var source = Substitute.For<IAgentRunsPaneSource>();
        source.ListAsync(null, Arg.Any<CancellationToken>()).Returns(_ => new AgentRunPage([current], null));
        source.ReadAsync(id, Arg.Any<CancellationToken>()).Returns(_ => new AgentRunDetail(current, null, null));
        source.CancelAsync(id, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            current = current with { CancelRequested = true, Message = "Cancellation requested." };
            return true;
        });
        await using var ui = CreateContext(source, owner, out var changes);
        var tab = Render(ui, owner);
        tab.Find("[data-run-id]").Click();
        Assert.Equal("Queued", tab.Find(".pane-detail__meta .status-chip").TextContent);

        current = current with { Status = WorkItemStatus.Running, StartedAt = Now };
        changes.Publish(Guid.NewGuid(), ChangeTopic.Jobs);
        Assert.Equal("Queued", tab.Find(".pane-detail__meta .status-chip").TextContent);
        changes.Publish(owner, ChangeTopic.Jobs);
        tab.WaitForAssertion(() => Assert.Equal("Running", tab.Find(".pane-detail__meta .status-chip").TextContent));

        tab.Find(".pane-detail__actions button").Click();
        await source.Received(1).CancelAsync(id, Arg.Any<CancellationToken>());
        Assert.Equal("Cancelling", tab.Find(".pane-detail__meta .status-chip").TextContent);
        Assert.Empty(tab.FindAll(".pane-detail__actions button"));

        current = current with { Status = WorkItemStatus.Cancelled, CompletedAt = Now, Message = "Cancelled." };
        changes.Publish(owner, ChangeTopic.Jobs);
        tab.WaitForAssertion(() => Assert.Equal("Cancelled", tab.Find(".pane-detail__meta .status-chip").TextContent));
        Assert.Equal("Cancelled", tab.Find(".run-list .status-chip").TextContent);
    }

    private static AgentRunSummary Run(WorkItemStatus status) => new(Guid.NewGuid(), "briefing", "v2", "Scheduled",
        status, Now.AddMinutes(-5), Now.AddMinutes(-4), Now, Now, false, status.ToString());

    private static BunitContext CreateContext(IAgentRunsPaneSource source, Guid owner, out FakeOwnerChanges changes)
    {
        var ui = new BunitContext();
        changes = new FakeOwnerChanges(owner);
        ui.Services.AddSingleton<IOwnerChanges>(changes);
        ui.Services.AddSingleton(source);
        ui.Services.AddSingleton(Substitute.For<IPaneFailures>());
        return ui;
    }

    private static IRenderedComponent<AgentRunsTab> Render(BunitContext ui, Guid owner) =>
        ui.Render<AgentRunsTab>(parameters => parameters.Add(tab => tab.Context, new([], null, default, default, OwnerId: owner)));
}
