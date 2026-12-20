using System.Security.Claims;
using System.Text.Json;
using Bunit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Messages;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Fakes;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class MessagesPaneSourceTests
{
    private static readonly Guid Alice = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly MessageConnection Chat = new("planning", new MessageSourceKind("Test chat"),
        MessageConnectionState.Connected, "Release room", Now.AddMinutes(-3));

    [Fact]
    public async Task ASecondSourceKindFlowsFromTheThreadListThroughTheDigestAndActionItems()
    {
        var chat = Thread("synthetic:release", Chat, "Release checklist", "Please post the checklist by Friday.", needsYou: true);
        var mail = Thread("mail.work.release", new("work", MessageSourceKind.Outlook, MessageConnectionState.Connected, "Work"),
            "Release schedule", "The release is on track.");
        var agent = new FakeAIAgent("""
            {"summaries":[{"thread":"t1","summary":"A checklist is requested."},{"thread":"t2","summary":"The release is on track."}],
             "topics":[{"title":"Release","threads":["t1","t2"]}],
             "actions":[{"thread":"t1","action":"Post the checklist","askedOf":"me","due":"2026-12-18","dueText":"by Friday"}]}
            """);
        var store = Substitute.For<IMessageDigestStore>();
        MessageDigest? saved = null;
        store.SaveAsync(Arg.Is<JobLease>(lease => lease.OwnerId == Alice), Arg.Any<MessageDigest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                saved = call.Arg<MessageDigest>();
                return Task.CompletedTask;
            });
        store.ReadAsync(Arg.Any<CancellationToken>()).Returns(_ => saved);
        store.ReadActionItemStatesAsync(Arg.Any<CancellationToken>()).Returns(new Dictionary<string, ActionItemState>());

        await using var ui = new BunitContext();
        ui.AddAuthorization().SetAuthorized("Alice").SetClaims(new Claim(OwnerIdentity.ClaimType, Alice.ToString()));
        ui.Services.AddOwnerChanges();
        ui.Services.AddLogging()
            .AddSingleton<IConfiguration>(new ConfigurationManager())
            .AddSingleton<TimeProvider>(new FakeTimeProvider(Now))
            .AddSingleton<IAgentFactory>(new FakeAgentFactory(agent))
            .AddSingleton<IMessageThreadSource>(new FakeThreadSource(new TayOs.Tests.Infrastructure.TestCurrentUser(Alice)).Add(Alice, chat, mail))
            .AddSingleton<IMessageDigestStore>(store)
            .AddSingleton<ICurrentUser>(new TayOs.Tests.Infrastructure.TestCurrentUser(Alice))
            .AddSingleton(Substitute.For<IAgentOrchestratorService>())
            .AddSharedPaneInputs()
            .AddMessagesPaneInputs()
            .AddTayOsCopilotJobs();
        var job = new JobSnapshot { Id = Guid.NewGuid(), OwnerId = Alice, ExecutionUser = TestUsers.Identity(Alice), Kind = MailJobKinds.DigestMessages };
        await using var scope = ui.Services.CreateAsyncScope();
        var registration = ui.Services.GetServices<JobHandlerRegistration>().Single(handler => handler.Kind == job.Kind);
        await registration.RunAsync(scope.ServiceProvider, JsonSerializer.Serialize(new DashboardJobPayload("messages", "Refresh", null)),
            new JobExecution(job, Substitute.For<IJobLeaseStore>()), default);

        var tab = ui.Render<MessagesTab>(parameters => parameters.Add(t => t.Context, new PaneViewContext([], null, default, default, OwnerId: Alice)));

        Assert.Equal(["Release checklist", "Release schedule"],
            tab.FindAll(".thread-row__subject").Select(element => element.TextContent).Order(StringComparer.Ordinal));
        Assert.Contains("Release room (Test chat)", tab.Find(".messages-freshness").TextContent);
        Assert.Contains("Synced 3 minutes ago", tab.Find(".messages-freshness").TextContent);
        Rail(tab, "Digest").Click();
        Assert.Equal("Release", tab.Find(".digest-topic h4").TextContent);
        Assert.Equal(["A checklist is requested.", "The release is on track."],
            tab.FindAll(".digest-summary").Select(element => element.TextContent));
        Rail(tab, "Action items").Click();
        var item = tab.Find(".action-item");
        Assert.Equal("Post the checklist", item.QuerySelector(".action-text")?.TextContent);
        Assert.Equal("2026-12-18", item.QuerySelector("time")?.GetAttribute("datetime"));
        tab.Find(".action-item button.action-thread").Click();
        Assert.Equal("Release checklist", tab.Find(".pane-detail h3").TextContent);
        Assert.Equal("true", tab.FindAll(".thread-row").Single(row => row.TextContent.Contains("Release checklist")).GetAttribute("aria-current"));
        Assert.Single(agent.Runs);
    }

    private static AngleSharp.Dom.IElement Rail(IRenderedComponent<MessagesTab> tab, string text) =>
        tab.FindAll(".pane-rail-item").Single(item => item.QuerySelector(".pane-rail-item__text")?.TextContent == text);

    [Fact]
    public async Task LookingUpGuessedKeysOnlyReturnsTheCallersThreads()
    {
        // Both owners use the same connection alias; the keys are opaque and owner-specific.
        var mine = Thread("synthetic:alice", Chat, "Alice release", "Alice's notes.");
        var theirs = Thread("synthetic:bob", Chat, "Bob release", "Bob's notes.");
        ServiceProvider Create(Guid owner) => new ServiceCollection()
            .AddSingleton<IMessageThreadSource>(new FakeThreadSource(new TayOs.Tests.Infrastructure.TestCurrentUser(owner))
                .Add(Alice, mine).Add(Bob, theirs))
            .AddMessagesPaneInputs()
            .BuildServiceProvider();
        await using var alice = Create(Alice);
        await using var bob = Create(Bob);
        var keys = new[] { mine.Key, theirs.Key };

        Assert.Equal(mine.Key, Assert.Single(await alice.GetRequiredService<IMessagesPaneSource>().ReadThreadsAsync(keys, default)).Key);
        Assert.Equal(theirs.Key, Assert.Single(await bob.GetRequiredService<IMessagesPaneSource>().ReadThreadsAsync(keys, default)).Key);
    }

    private static MessageThread Thread(string key, MessageConnection connection, string subject, string text, bool needsYou = false) =>
        new(key, connection, subject, Now.AddHours(-1), needsYou, ["Dana"], [new("Dana", Now.AddHours(-1), text)]);
}
