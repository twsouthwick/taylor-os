using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components.Panes.CopilotSessions;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class CopilotSessionsPaneSourceTests
{
    private static readonly Guid Alice = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SourceResolvesWithTheScopedOrchestrator()
    {
        using var provider = new ServiceCollection()
            .AddSingleton(Substitute.For<ICopilotSessionStore>())
            .AddScoped(_ => Substitute.For<IAgentOrchestratorService>())
            .AddCopilotSessionsPaneInputs()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        using var alice = provider.CreateScope();
        using var bob = provider.CreateScope();

        Assert.NotSame(alice.ServiceProvider.GetRequiredService<ICopilotSessionsPaneSource>(),
            bob.ServiceProvider.GetRequiredService<ICopilotSessionsPaneSource>());
    }

    [Fact]
    public async Task AnotherOwnersSessionIsNotFoundAndItsEventsAreNotRead()
    {
        var store = Substitute.For<ICopilotSessionStore>();
        var sessionId = Guid.NewGuid();
        store.GetAsync(Bob, sessionId, Arg.Any<CancellationToken>()).Returns(View(sessionId, Guid.NewGuid(), CopilotSessionStatus.Running));
        var source = new CopilotSessionsPaneSource(store, Substitute.For<IAgentOrchestratorService>());

        Assert.Null(await source.ReadAsync(Alice, sessionId, 0, 10, CancellationToken.None));
        await store.DidNotReceiveWithAnyArgs().ReadEventsAsync(default, default, default, default, default);
    }

    [Fact]
    public async Task ReadsAPageOfEventsAsTextWithTheLinkedJob()
    {
        var store = Substitute.For<ICopilotSessionStore>();
        var jobs = Substitute.For<IAgentOrchestratorService>();
        var sessionId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        store.GetAsync(Alice, sessionId, Arg.Any<CancellationToken>()).Returns(View(sessionId, jobId, CopilotSessionStatus.Running));
        store.ReadEventsAsync(Alice, sessionId, 4, 4, Arg.Any<CancellationToken>()).Returns(
        [
            new CopilotSessionEventView(5, CopilotSessionEventType.UserMessage, Now, new JsonObject { ["text"] = "<b>Hi</b>" }),
            new CopilotSessionEventView(6, CopilotSessionEventType.ToolCall, Now,
                new JsonObject { ["tool"] = "search", ["arguments"] = new JsonObject { ["q"] = "<x>" } }),
            new CopilotSessionEventView(7, CopilotSessionEventType.ToolFailed, Now, new JsonObject { ["tool"] = "search", ["error"] = "timeout" }),
            new CopilotSessionEventView(8, CopilotSessionEventType.AssistantMessage, Now, null),
        ]);
        jobs.GetByIdAsync(jobId.ToString(), Arg.Any<CancellationToken>()).Returns(
            new WorkItemProgress(jobId.ToString(), "mail", "Summarize Inbox", WorkItemStatus.Running, 0, "", Now, [], [], JobKind.SummarizeMessages));
        var source = new CopilotSessionsPaneSource(store, jobs);

        var page = await source.ReadAsync(Alice, sessionId, 4, 3, CancellationToken.None);

        Assert.NotNull(page);
        Assert.True(page.HasMore);
        Assert.Equal(("Summarize Inbox", JobKind.SummarizeMessages, CopilotSessionState.Running),
            (page.Session.JobTitle, page.Session.Workflow, page.Session.Status));
        Assert.Equal(
            [
                new CopilotSessionEntry(5, CopilotSessionEntryKind.UserMessage, Now, null, "<b>Hi</b>"),
                new CopilotSessionEntry(6, CopilotSessionEntryKind.ToolCall, Now, "search", "{\n  \"q\": \"<x>\"\n}"),
                new CopilotSessionEntry(7, CopilotSessionEntryKind.ToolFailed, Now, "search", "timeout"),
            ],
            page.Entries);
        Assert.False(CopilotSessionsPaneSource.Entry(
            new CopilotSessionEventView(8, CopilotSessionEventType.AssistantMessage, Now, null)).Readable);
    }

    [Fact]
    public async Task ListResolvesJobsOutsideTheRecentJobList()
    {
        var store = Substitute.For<ICopilotSessionStore>();
        var jobs = Substitute.For<IAgentOrchestratorService>();
        var recent = Guid.NewGuid();
        var older = Guid.NewGuid();
        store.ListAsync(Alice, CopilotSessionsPaneSource.ListLimit, Arg.Any<CancellationToken>()).Returns(
            [View(Guid.NewGuid(), recent, CopilotSessionStatus.Completed), View(Guid.NewGuid(), older, CopilotSessionStatus.Cancelled)]);
        jobs.GetAllAsync(Arg.Any<CancellationToken>()).Returns([Job(recent, "Recent")]);
        jobs.GetByIdAsync(older.ToString(), Arg.Any<CancellationToken>()).Returns(Job(older, "Older"));
        var source = new CopilotSessionsPaneSource(store, jobs);

        var sessions = await source.ListAsync(Alice, CancellationToken.None);

        Assert.Equal([("Recent", CopilotSessionState.Completed), ("Older", CopilotSessionState.Cancelled)],
            sessions.Select(s => (s.JobTitle, s.Status)));
        await jobs.DidNotReceive().GetByIdAsync(recent.ToString(), Arg.Any<CancellationToken>());
    }

    private static CopilotSessionView View(Guid id, Guid jobId, CopilotSessionStatus status) =>
        new(id, jobId, 1, "agent", "model", status, Now.AddMinutes(-1), status == CopilotSessionStatus.Running ? null : Now);

    private static WorkItemProgress Job(Guid id, string title) =>
        new(id.ToString(), "test", title, WorkItemStatus.Completed, 100, "", Now, [], [], JobKind.DigestMessages);
}
