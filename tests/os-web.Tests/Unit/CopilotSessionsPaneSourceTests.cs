using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components.Panes.Agents;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;
using CopilotSessionsPaneSource = TayOs.Components.Panes.Agents.AgentsPaneInputs.CopilotSessionsPaneSource;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class CopilotSessionsPaneSourceTests
{
    private static readonly Guid Alice = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task LinkBindsOnePaneSourcePerOpenedUser()
    {
        // Arrange
        using var services = new ServiceCollection().BuildServiceProvider();
        var link = new AgentsPaneInputs.Link();
        var alice = User(Substitute.For<ICopilotSessionReader>(), Substitute.For<IAgentOrchestratorService>());
        var bob = TestUsers.Features(Guid.NewGuid());
        await link.BindAsync(bob, services);

        // Act
        await link.BindAsync(alice, services);

        // Assert
        Assert.IsType<CopilotSessionsPaneSource>(alice.Features.Get<ICopilotSessionsPaneSource>());
        Assert.Null(bob.Features.Get<ICopilotSessionsPaneSource>());
    }

    [Fact]
    public void SerializedToolDataIsRedactedAfterDecodingWithoutChangingTheSavedPayload()
    {
        // Arrange
        const string stored = """[{"\u0063redential":"hidden","nested":{"label":"visible","body":"\u0070assword: hidden"}}]""";
        var payload = new JsonObject { ["result"] = stored };

        // Act
        var projected = CopilotSessionsPaneSource.Entry(new(1, CopilotSessionEventType.ToolResult, Now, payload));

        // Assert
        var row = JsonElement.Parse(projected.Text!)[0];
        Assert.Equal("[REDACTED]", row.GetProperty("credential").GetString());
        Assert.Equal("visible", row.GetProperty("nested").GetProperty("label").GetString());
        Assert.DoesNotContain("hidden", row.GetProperty("nested").GetProperty("body").GetString());
        Assert.Equal(stored, payload["result"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnotherOwnersSessionIsNotFoundAndItsEventsAreNotRead()
    {
        // Arrange
        // The store is scoped to the signed-in user, so another owner's session is never found.
        var store = Substitute.For<ICopilotSessionStore>();
        var sessionId = Guid.NewGuid();
        var source = new CopilotSessionsPaneSource(User(store, Substitute.For<IAgentOrchestratorService>()));

        // Act
        var page = await source.ReadAsync(sessionId, 0, 10, CancellationToken.None);

        // Assert
        Assert.Null(page);
        await store.DidNotReceiveWithAnyArgs().ReadEventsAsync(default, default, default, default);
    }

    [Fact]
    public async Task ReadsAPageOfEventsAsTextWithTheLinkedJob()
    {
        // Arrange
        var store = Substitute.For<ICopilotSessionStore>();
        var jobs = Substitute.For<IAgentOrchestratorService>();
        var sessionId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        store.GetAsync(sessionId, Arg.Any<CancellationToken>()).Returns(View(sessionId, jobId, CopilotSessionStatus.Running));
        store.ReadEventsAsync(sessionId, 4, 4, Arg.Any<CancellationToken>()).Returns(
        [
            new CopilotSessionEventView(5, CopilotSessionEventType.UserMessage, Now, new JsonObject { ["text"] = "<b>Hi</b>" }),
            new CopilotSessionEventView(6, CopilotSessionEventType.ToolCall, Now,
                new JsonObject { ["tool"] = "search", ["arguments"] = new JsonObject { ["q"] = "<x>" } }),
            new CopilotSessionEventView(7, CopilotSessionEventType.ToolFailed, Now, new JsonObject { ["tool"] = "search", ["error"] = "timeout" }),
            new CopilotSessionEventView(8, CopilotSessionEventType.AssistantMessage, Now, null),
        ]);
        jobs.GetByIdAsync(jobId.ToString(), Arg.Any<CancellationToken>()).Returns(
            new WorkItemProgress(jobId.ToString(), "mail", "Summarize Inbox", WorkItemStatus.Running, 0, "", Now, [], [], MailJobKinds.SummarizeMessages));
        var source = new CopilotSessionsPaneSource(User(store, jobs));

        // Act
        var page = await source.ReadAsync(sessionId, 4, 3, CancellationToken.None);

        // Assert
        Assert.NotNull(page);
        Assert.True(page.HasMore);
        Assert.Equal(("Summarize Inbox", MailJobKinds.SummarizeMessages, CopilotSessionState.Running),
            (page.Session.JobTitle, page.Session.Workflow, page.Session.Status));
        Assert.Equal(
            [
                new CopilotSessionEntry(5, CopilotSessionEntryKind.UserMessage, Now, null, "<b>Hi</b>"),
                new CopilotSessionEntry(6, CopilotSessionEntryKind.ToolCall, Now, "search", "{\n  \"q\": \"<x>\"\n}"),
                new CopilotSessionEntry(7, CopilotSessionEntryKind.ToolFailed, Now, "search", "timeout"),
            ],
            page.Entries);
    }

    [Fact]
    public void AnAssistantMessageWithoutAPayloadIsNotReadable()
    {
        // Arrange
        var message = new CopilotSessionEventView(8, CopilotSessionEventType.AssistantMessage, Now, null);

        // Act
        var entry = CopilotSessionsPaneSource.Entry(message);

        // Assert
        Assert.False(entry.Readable);
    }

    [Fact]
    public async Task ListResolvesJobsOutsideTheRecentJobList()
    {
        // Arrange
        var store = Substitute.For<ICopilotSessionStore>();
        var jobs = Substitute.For<IAgentOrchestratorService>();
        var recent = Guid.NewGuid();
        var older = Guid.NewGuid();
        store.ListAsync(CopilotSessionsPaneSource.ListLimit, Arg.Any<CancellationToken>()).Returns(
            [View(Guid.NewGuid(), recent, CopilotSessionStatus.Completed), View(Guid.NewGuid(), older, CopilotSessionStatus.Cancelled)]);
        jobs.GetAllAsync(Arg.Any<CancellationToken>()).Returns([Job(recent, "Recent")]);
        jobs.GetByIdAsync(older.ToString(), Arg.Any<CancellationToken>()).Returns(Job(older, "Older"));
        var source = new CopilotSessionsPaneSource(User(store, jobs));

        // Act
        var sessions = await source.ListAsync(CancellationToken.None);

        // Assert
        Assert.Equal([("Recent", CopilotSessionState.Completed), ("Older", CopilotSessionState.Cancelled)],
            sessions.Select(s => (s.JobTitle, s.Status)));
        await jobs.DidNotReceive().GetByIdAsync(recent.ToString(), Arg.Any<CancellationToken>());
    }

    private static ITayOsUser User(ICopilotSessionReader store, IAgentOrchestratorService jobs)
    {
        var user = TestUsers.Features(Alice);
        user.Features.Set(store);
        user.Features.Set(jobs);
        return user;
    }

    private static CopilotSessionView View(Guid id, Guid jobId, CopilotSessionStatus status) =>
        new(id, jobId, 1, "agent", "model", status, Now.AddMinutes(-1), status == CopilotSessionStatus.Running ? null : Now);

    private static WorkItemProgress Job(Guid id, string title) =>
        new(id.ToString(), "test", title, WorkItemStatus.Completed, 100, "", Now, [], [], MailJobKinds.DigestMessages);
}
