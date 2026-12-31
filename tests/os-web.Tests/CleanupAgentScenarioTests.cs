using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Fakes;
using TayOs.Tests.Infrastructure;
using Xunit;
using static TayOs.Tests.CleanupScenarioTests;

namespace TayOs.Tests;

/// <summary>
/// An agentic cleanup turn through <c>AddMail()</c>: Copilot gets three read-only, owner-scoped tools over the synced
/// Inbox, and its only output is a preview the owner confirms like any other.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class CleanupAgentScenarioTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task AProposalNamesOnlyListedMessagesKeepsOnlyEligibleMailAndAppliesThroughTheConfirmedFlow()
    {
        // Arrange
        string? listed = null;
        string? rejected = null;
        var handledWhileWorking = false;
        var searches = new List<string>();
        var embeddings = new KeywordEmbeddings(("digest 12", Axis(0)), ("review this", [0.99f, 0.1f]), ("digest 13", [0.9f, 0.4f]),
            ("Sale", Axis(1)));
        await using var turn = await TurnHost.CreateAsync(postgres, async (host, ct) =>
        {
            listed = await host.InvokeAsync("list_group", new { sender = "@example.test" }, ct);
            var ids = Refs(listed);
            // Search needs an id from this turn rather than a provider id, and skips mail that needs the owner even when it is nearest.
            searches.Add(await host.InvokeAsync("search_similar", new { id = "n1" }, ct));
            searches.Add(await host.InvokeAsync("search_similar", new { id = ids["Re: Weekly digest 12"], limit = 1 }, ct));
            rejected = await host.InvokeAsync("propose_plan",
                new { groups = new[] { new { action = "archive", reason = "x", ids = new[] { "n1" } } } }, ct);
            // The owner handles n2 while Copilot works, so it must not be part of the preview.
            handledWhileWorking = await host.Test.Inbox.SetHandledAsync(host.Alias, "n2", true, ct);
            await host.InvokeAsync("propose_plan", new
            {
                groups = new[]
                {
                    new { action = "delete", reason = "Old newsletters, as you asked.", ids = new[] { ids["Re: Weekly digest 12"], ids["Weekly digest 13"], ids["Re: Weekly digest 12"] } },
                    new { action = "archive", reason = "Promotions.", ids = new[] { ids["Sale ends today"] } }
                }
            }, ct);
            return "Proposed cleaning up 3 messages.";
        }, services => services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(embeddings));
        var (alias, _) = await turn.ConnectAsync();
        await EmbedAsync(turn.Test, turn.Test.OwnerId);

        // Act
        var (outcome, jobId) = await turn.RunAsync(alias, new CleanupChatTurn("Delete newsletters, archive promotions."));
        var plan = Assert.IsType<CleanupPlanView>(await Plans(turn.Test).GetAsync(jobId, default));
        var writesBeforeConfirm = turn.Test.Provider.AttemptedWrites.Count;
        // The proposal moves mail only after the owner confirms its exact digest, and each item is checked again.
        var wrongDigest = await Record.ExceptionAsync(() => turn.Test.Orchestrator.QueueAsync(Apply(alias, plan, "not-the-digest")));
        var apply = await turn.Test.Orchestrator.QueueAsync(Apply(alias, plan, plan.Digest));
        await turn.Test.ClassifyAsync(turn.Test.OwnerId, alias, ("p1", MailCategory.Reply, MailSuggestion.Delete));
        await turn.Test.RunAsync(Guid.Parse(apply.Id));

        // Assert
        Assert.True(handledWhileWorking);
        // Only eligible mail is listed (never r1, h1 or k1), by per-turn id and parsed sender address.
        Assert.Equal(3, JsonDocument.Parse(listed!).RootElement.GetProperty("total").GetInt32());
        Assert.Equal(["Re: Weekly digest 12", "Sale ends today", "Weekly digest 13"], Refs(listed!).Keys.Order());
        Assert.DoesNotContain("\"n1\"", listed, StringComparison.Ordinal);
        Assert.Contains("\"sender\":\"news@example.test\"", listed, StringComparison.Ordinal);
        Assert.DoesNotContain("News <", listed, StringComparison.Ordinal);
        Assert.StartsWith("Error:", rejected, StringComparison.Ordinal);
        Assert.StartsWith("Error:", searches[0], StringComparison.Ordinal);
        var similar = Assert.Single(JsonDocument.Parse(searches[1]).RootElement.GetProperty("messages").EnumerateArray());
        Assert.Equal("Weekly digest 13", similar.GetProperty("subject").GetString());
        Assert.InRange(similar.GetProperty("similarity").GetDouble(), 0.85, 1);
        Assert.Equal((CleanupPlanSource.Agent, CleanupPlanStatus.Prepared, 2), (plan.Source, plan.Status, plan.Included));
        Assert.Collection(plan.Groups.OrderBy(g => g.Subject),
            news =>
            {
                Assert.Equal((1, GmailCleanupDestination.Trash), (news.Count, news.DestinationId));
                Assert.Contains("Old newsletters, as you asked.", news.MatchReason, StringComparison.Ordinal);
            },
            promo => Assert.Equal((1, GmailCleanupDestination.Archive), (promo.Count, promo.DestinationId)));
        Assert.Equal(["Copilot", "Ask Copilot"], outcome.Result.Summaries.Take(2).Select(s => s.Title));
        Assert.Equal("2 messages in 2 groups. 1 proposed messages were left out because they need you, are kept or changed.",
            outcome.Result.Summaries[1].Value);
        Assert.Equal(["list_group", "search_similar", "search_similar", "propose_plan", "propose_plan"],
            outcome.Result.Summaries.Skip(2).Select(s => s.Title));
        Assert.DoesNotContain(outcome.Result.Summaries.Skip(2), s => s.Value.Contains("news", StringComparison.OrdinalIgnoreCase));
        // Only the reply becomes a card, with facts and no actions; the preview stays the typed cleanup review.
        var card = Assert.IsType<TayOs.Cards.CardParseResult.Success>(TayOs.Cards.CardParser.Parse(outcome.Result.CardJson!)).Card;
        Assert.Collection(card.Body,
            reply => Assert.Equal("Proposed cleaning up 3 messages.", Assert.IsType<TayOs.Cards.TextBlock>(reply).Text),
            facts => Assert.Equal(
                [new("Proposed", "2 messages in 2 groups, ready for you to review"), new TayOs.Cards.Fact("Lookups", "5 read-only tool calls")],
                Assert.IsType<TayOs.Cards.FactSet>(facts).Facts.ToArray()));
        Assert.Equal(0, writesBeforeConfirm);
        Assert.IsType<InvalidOperationException>(wrongDigest);
        var write = Assert.Single(turn.Test.Provider.AttemptedWrites);
        Assert.Equal(("n1", GmailCleanupDestination.Trash), (write.MessageId, write.Destination));
    }

    [PostgresFact]
    public async Task ToolsReadOnlyTheOwnersMailAndTheQueueChecksTheChatBeforeCopilotRuns()
    {
        // Arrange
        string? listed = null;
        await using var turn = await TurnHost.CreateAsync(postgres, async (host, ct) =>
        {
            listed = await host.InvokeAsync("list_group", new { }, ct);
            return "Listed.";
        });
        var test = turn.Test;
        var (alias, _) = await turn.ConnectAsync();
        var (bobs, _) = await test.ConnectAsync(test.OtherOwnerId, ConnectedAccountProviders.Google, "bob", cleanup: true);
        await test.SeedAsync(test.OtherOwnerId, bobs, InboxDatabaseTest.Message("b1", "Bob's own newsletter"));
        await test.ClassifyAsync(test.OtherOwnerId, bobs, ("b1", MailCategory.None, MailSuggestion.Archive));
        TabWorkRequest[] invalid =
        [
            new(Guid.NewGuid().ToString("N"), "mail", "Ask Copilot", Kind: MailJobKinds.AgenticCleanupTurn, ConnectionAlias: alias),
            Turn(alias, new CleanupChatTurn(new string('a', CleanupChatTurn.MaxMessageLength + 1))),
            Turn(alias, new CleanupChatTurn("List.")) with { MessageId = "n1", Thread = true },
            new(Guid.NewGuid().ToString("N"), "mail", "Preview", Kind: MailJobKinds.BuildCleanupPreview, ConnectionAlias: alias)
            {
                Input = new CleanupChatTurn("Archive.")
            }
        ];

        // Act
        await turn.RunAsync(alias, new CleanupChatTurn("List."));
        // Bob can't ask for a turn on Alice's mailbox.
        var bobTurn = await Record.ExceptionAsync(() => test.Bob.Jobs.QueueAsync(Turn(alias, new CleanupChatTurn("List."))));
        var rejected = new List<Exception?>();
        foreach (var request in invalid)
            rejected.Add(await Record.ExceptionAsync(() => test.Orchestrator.QueueAsync(request)));

        // Assert
        Assert.DoesNotContain("Bob's own newsletter", listed, StringComparison.Ordinal);
        Assert.DoesNotContain("Bob", turn.Prompt(), StringComparison.Ordinal);
        Assert.Equal(3, JsonDocument.Parse(listed!).RootElement.GetProperty("total").GetInt32());
        Assert.IsType<InvalidOperationException>(bobTurn);
        Assert.All(rejected, error => Assert.IsType<InvalidOperationException>(error));
        Assert.Single(turn.Factory.Requests);
    }

    private static TabWorkRequest Turn(string alias, CleanupChatTurn chat) =>
        new(Guid.NewGuid().ToString("N"), "mail", "Ask Copilot", Kind: MailJobKinds.AgenticCleanupTurn, ConnectionAlias: alias)
        {
            Input = chat
        };

    /// <summary>The per-turn id of each listed message, by subject.</summary>
    private static Dictionary<string, string> Refs(string listed) =>
        JsonDocument.Parse(listed).RootElement.GetProperty("messages").EnumerateArray()
            .ToDictionary(m => m.GetProperty("subject").GetString()!, m => m.GetProperty("id").GetString()!);

    /// <summary>
    /// A host whose scripted Copilot calls the turn's tools through <see cref="Run"/>, then replies with the text it
    /// returns.
    /// </summary>
    private sealed class TurnHost : IAsyncDisposable
    {
        private TurnHost(InboxDatabaseTest test, FakeAgentFactory factory, FakeAIAgent agent) =>
            (Test, Factory, Agent) = (test, factory, agent);

        public InboxDatabaseTest Test { get; }
        public FakeAgentFactory Factory { get; }
        public FakeAIAgent Agent { get; }
        public Func<TurnHost, CancellationToken, Task<string>> Run { get; set; } = null!;
        public string Alias { get; private set; } = null!;

        public static async Task<TurnHost> CreateAsync(PostgresFixture postgres, Func<TurnHost, CancellationToken, Task<string>> run,
            Action<IServiceCollection>? configure = null)
        {
            TurnHost host = null!;
            var agent = new FakeAIAgent([.. Enumerable.Range(0, 4).Select(_ => (object)new Func<CancellationToken, Task<AgentResponse>>(
                async ct => new AgentResponse(new ChatMessage(ChatRole.Assistant,
                    JsonSerializer.Serialize(new { reply = await host.Run(host, ct) })))))]);
            var factory = new FakeAgentFactory(agent);
            var test = await InboxDatabaseTest.CreateAsync(postgres, services =>
            {
                services.AddSingleton<IAgentFactory>(factory);
                configure?.Invoke(services);
            });
            host = new TurnHost(test, factory, agent) { Run = run };
            return host;
        }

        /// <summary>Connects Alice's Gmail with cleanup on and seeds the standard Inbox.</summary>
        public async Task<(string Alias, ProviderAccountKey Mailbox)> ConnectAsync(params (InboxMessage, MailSuggestion)[] extra)
        {
            var connected = await Test.ConnectAsync(Test.OwnerId, ConnectedAccountProviders.Google, "alice", cleanup: true);
            Alias = connected.Alias;
            await SeedStandardAsync(Test, Test.OwnerId, Alias, extra);
            return connected;
        }

        public async Task<(JobOutcome Outcome, Guid JobId)> RunAsync(string alias, CleanupChatTurn chat)
        {
            var job = await Test.Orchestrator.QueueAsync(Turn(alias, chat));
            var id = Guid.Parse(job.Id);
            return (await Test.RunAsync(id), id);
        }

        public string Prompt() => Assert.Single(Agent.Runs[^1]).Text;

        /// <summary>Calls one of the current turn's tools as the model would.</summary>
        public async Task<string> InvokeAsync(string tool, object arguments, CancellationToken ct)
        {
            var function = (AIFunction)Factory.Requests[^1].Request.Tools.Single(t => t.Name == tool);
            var element = JsonSerializer.SerializeToElement(arguments);
            var args = new AIFunctionArguments(element.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value));
            var result = await function.InvokeAsync(args, ct);
            return result is JsonElement { ValueKind: JsonValueKind.String } text ? text.GetString()! : result?.ToString() ?? "";
        }

        public ValueTask DisposeAsync() => Test.DisposeAsync();
    }
}
