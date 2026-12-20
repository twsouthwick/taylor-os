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

    [Fact]
    public async Task BuiltInLaunchRequiresAnExplicitSourceAndConsentAndFollowsTheNewRun()
    {
        var owner = Guid.NewGuid();
        var current = Run(WorkItemStatus.Queued);
        var history = Substitute.For<IAgentRunsPaneSource>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([current], null));
        history.ReadAsync(current.Id, Arg.Any<CancellationToken>()).Returns(new AgentRunDetail(current, null, null));
        var catalog = Substitute.For<IBuiltInAgentsPaneSource>();
        catalog.LoadAsync(Arg.Any<CancellationToken>()).Returns(new BuiltInAgentsPage(
            [new("test.brief", "1", "Daily Briefing", "Summarize sources.",
                [new("test.mail", "Mail", "Read mail.", false, [], "Connect and sync a mailbox in Mail."),
                    new("test.feed", "News", "Read news.", true, [new("feed-1", "Selected feed")])], 1)], null));
        catalog.StartAsync("test.brief", "1", Arg.Is<IReadOnlyDictionary<string, string>>(
                items => items.Count == 1 && items["test.feed"] == "feed-1"), true, Arg.Any<CancellationToken>())
            .Returns(new BuiltInAgentStart(current.Id, null));
        await using var ui = CreateContext(history, owner, out _, catalog);
        var tab = Render(ui, owner);

        tab.Find("section[aria-label='Built-in agents'] select").Change("0");
        Assert.Contains("Connect and sync a mailbox", tab.Markup);
        Assert.Contains("News (required)", tab.Markup);
        Assert.True(RunButton().HasAttribute("disabled"));
        tab.Find("input[type=checkbox]").Change(true);
        Assert.True(RunButton().HasAttribute("disabled"));
        tab.Find(".built-in-source:last-child select").Change("feed-1");
        Assert.True(RunButton().HasAttribute("disabled"));
        tab.Find("input[type=checkbox]").Change(true);
        Assert.False(RunButton().HasAttribute("disabled"));
        RunButton().Click();
        tab.WaitForAssertion(() => Assert.Contains("Agent run queued.", tab.Markup));
        await history.Received(1).ReadAsync(current.Id, Arg.Any<CancellationToken>());

        AngleSharp.Dom.IElement RunButton() => tab.FindAll("section[aria-label='Built-in agents'] button")
            .Single(button => button.TextContent.Trim() == "Run agent");
    }

    private static AgentRunSummary Run(WorkItemStatus status) => new(Guid.NewGuid(), "briefing", "v2", "Scheduled",
        status, Now.AddMinutes(-5), Now.AddMinutes(-4), Now, Now, false, status.ToString());

    [Fact]
    public async Task CopiesBuiltInSourceSelectionsAndAllowsEditingThePrivateDraft()
    {
        var owner = Guid.NewGuid();
        var history = Substitute.For<IAgentRunsPaneSource>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        var catalog = Substitute.For<IBuiltInAgentsPaneSource>();
        catalog.LoadAsync(Arg.Any<CancellationToken>()).Returns(new BuiltInAgentsPage(
            [new("plugin.brief", "1", "Brief", "Summarize sources.",
                [new("plugin.feed", "Feed reader", "Read feed.", true, [new("feed-1", "Selected feed")])], 1)], null));
        var agents = Substitute.For<IPrivateAgentsPaneSource>();
        agents.LoadAsync(Arg.Any<CancellationToken>()).Returns(new PrivateAgentsPage([],
            [new("plugin.feed", "Feed reader", "Read feed.", "Public feed",
                [new("feed-1", "Selected feed")], false, null)], null));
        agents.PrepareCopyAsync(Arg.Is<BuiltInAgentCopy>(copy => copy.Id == "plugin.brief"
                && copy.Version == "1" && copy.Sources["plugin.feed"] == "feed-1"), Arg.Any<CancellationToken>())
            .Returns(new PrivateAgentDraft(null, null, "Brief", "Summarize sources.", [new("plugin.feed", true, "feed-1")]));
        await using var ui = CreateContext(history, owner, out _, catalog, agents);
        var tab = Render(ui, owner);

        tab.Find("section[aria-label='Built-in agents'] select").Change("0");
        tab.Find(".built-in-source select").Change("feed-1");
        tab.FindAll("button").Single(button => button.TextContent.Trim() == "Copy to my agents").Click();
        var section = tab.Find("section[aria-label='My agents']");
        Assert.Contains("Feed reader (Public feed)", section.TextContent);
        Assert.Equal("Brief", section.QuerySelector("input[maxlength='160']")!.GetAttribute("value"));
        section.QuerySelector("input[maxlength='160']")!.Change("Private brief");
        section.QuerySelector("textarea")!.Change("Use my instructions.");
        section.QuerySelectorAll("button").Single(button => button.TextContent.Trim() == "Save revision").Click();

        await agents.Received(1).SaveAsync(Arg.Is<PrivateAgentDraft>(draft =>
            draft.Id == null && draft.Revision == null && draft.Title == "Private brief" && draft.Instructions == "Use my instructions."
            && draft.Tools.Count == 1 && draft.Tools[0] == new PrivateAgentToolDraft("plugin.feed", true, "feed-1")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ShowsRevokedSourcesAndDoesNotRunAnArchivedDefinition()
    {
        var owner = Guid.NewGuid();
        var id = Guid.NewGuid();
        var history = Substitute.For<IAgentRunsPaneSource>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        var draft = new PrivateAgentDraft(id, 2, "Personal summary", "Summarize.", [new("plugin.feed", true, "feed-1")]);
        var card = new PrivateAgentCard(draft, false, ["plugin.feed"]);
        var agents = Substitute.For<IPrivateAgentsPaneSource>();
        agents.LoadAsync(Arg.Any<CancellationToken>()).Returns(_ => new PrivateAgentsPage([card],
            [new("plugin.feed", "Feed reader", "Read feed.", "Public feed", [], false, "Refresh News.")], null));
        agents.ArchiveAsync(id, 2, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            card = card with { Archived = true };
            return Task.CompletedTask;
        });
        await using var ui = CreateContext(history, owner, out _, agents: agents);
        var tab = Render(ui, owner);

        tab.Find("ul[aria-label='Private definitions'] button").Click();
        Assert.Contains("Source unavailable or access revoked", tab.Markup);
        Assert.True(tab.FindAll("button").Single(button => button.TextContent.Trim() == "Run private agent").HasAttribute("disabled"));
        tab.FindAll("button").Single(button => button.TextContent.Trim() == "Archive").Click();
        tab.FindAll("button").Single(button => button.TextContent.Trim() == "Confirm archive").Click();

        await agents.Received(1).ArchiveAsync(id, 2, Arg.Any<CancellationToken>());
        Assert.Contains("Archived agents can't start new runs.", tab.Markup);
        Assert.DoesNotContain("Run private agent", tab.Markup);
    }

    [Fact]
    public async Task SchedulesShowTimesAndErrorsAndEnableOnlyAfterApproval()
    {
        var owner = Guid.NewGuid();
        var current = Run(WorkItemStatus.Queued);
        var history = Substitute.For<IAgentRunsPaneSource>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([current], null));
        history.ReadAsync(current.Id, Arg.Any<CancellationToken>()).Returns(new AgentRunDetail(current, null, null));
        var id = Guid.NewGuid();
        var draft = new AgentScheduleDraft(id, 3, "private:agent", "0 9 * * 1-5", "America/Los_Angeles", new Dictionary<string, string>());
        var card = new AgentScheduleCard(draft, "Morning summary", false, ["Mon 2026-12-21 09:00 (UTC-08:00)", "Tue 2026-12-22 09:00 (UTC-08:00)"],
            "Fri 2026-12-18 09:00 (UTC-08:00)", current.Id, "Paused because hosted inference approval changed.");
        var schedules = Substitute.For<IAgentSchedulesPaneSource>();
        schedules.LoadAsync(Arg.Any<CancellationToken>()).Returns(_ => new AgentSchedulesPage([card],
            [new("private:agent", "Morning summary", [])], ["America/Los_Angeles", "UTC"], null));
        schedules.EnableAsync(id, 3, true, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            card = card with { Enabled = true, Error = null, Draft = draft with { Revision = 4 } };
            return Task.CompletedTask;
        });
        schedules.PreviewAsync("bad", "UTC", Arg.Any<CancellationToken>()).Returns(new AgentSchedulePreview([], "Enter five fields."));
        await using var ui = CreateContext(history, owner, out _, schedules: schedules);
        var tab = Render(ui, owner);
        var section = () => tab.Find("section[aria-label='Schedules']");

        Assert.Contains("Mon 2026-12-21 09:00 (UTC-08:00)", section().TextContent);
        Assert.Contains("Paused because hosted inference approval changed.", section().QuerySelector("[role=alert]")!.TextContent);
        Button("Show run").Click();
        await history.Received(1).ReadAsync(current.Id, Arg.Any<CancellationToken>());

        Button("Review and enable").Click();
        Assert.Contains("Tue 2026-12-22 09:00 (UTC-08:00)", section().QuerySelector("ul[aria-label='Upcoming times']")!.TextContent);
        Assert.True(Button("Enable schedule").HasAttribute("disabled"));
        section().QuerySelector(".schedule-enable input[type=checkbox]")!.Change(true);
        Button("Enable schedule").Click();
        await schedules.Received(1).EnableAsync(id, 3, true, Arg.Any<CancellationToken>());
        tab.WaitForAssertion(() => Assert.Contains("Pause schedule", section().TextContent));

        Button("New schedule").Click();
        section().QuerySelector("input[maxlength='120']")!.Change("bad");
        Button("Preview times").Click();
        tab.WaitForAssertion(() => Assert.Contains("Enter five fields.", section().TextContent));
        await schedules.DidNotReceive().SaveAsync(Arg.Any<AgentScheduleDraft>(), Arg.Any<CancellationToken>());

        AngleSharp.Dom.IElement Button(string text) => section().QuerySelectorAll("button").Single(button => button.TextContent.Trim() == text);
    }

    private static BunitContext CreateContext(IAgentRunsPaneSource source, Guid owner, out FakeOwnerChanges changes,
        IBuiltInAgentsPaneSource? catalog = null, IPrivateAgentsPaneSource? agents = null, IAgentSchedulesPaneSource? schedules = null)
    {
        var ui = new BunitContext();
        changes = new FakeOwnerChanges(owner);
        ui.Services.AddSingleton<IOwnerChanges>(changes);
        ui.Services.AddSingleton(source);
        if (catalog is null)
        {
            catalog = Substitute.For<IBuiltInAgentsPaneSource>();
            catalog.LoadAsync(Arg.Any<CancellationToken>()).Returns(new BuiltInAgentsPage([], null));
        }
        ui.Services.AddSingleton(catalog);
        if (agents is null)
        {
            agents = Substitute.For<IPrivateAgentsPaneSource>();
            agents.LoadAsync(Arg.Any<CancellationToken>()).Returns(new PrivateAgentsPage([], [], null));
        }
        ui.Services.AddSingleton(agents);
        if (schedules is null)
        {
            schedules = Substitute.For<IAgentSchedulesPaneSource>();
            schedules.LoadAsync(Arg.Any<CancellationToken>()).Returns(new AgentSchedulesPage([], [], [], null));
        }
        ui.Services.AddSingleton(schedules);
        ui.Services.AddSingleton(Substitute.For<IPaneFailures>());
        return ui;
    }

    private static IRenderedComponent<AgentRunsTab> Render(BunitContext ui, Guid owner) =>
        ui.Render<AgentRunsTab>(parameters => parameters.Add(tab => tab.Context, new([], null, default, default, OwnerId: owner)));
}
