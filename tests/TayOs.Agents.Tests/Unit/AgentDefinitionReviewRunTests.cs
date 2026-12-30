using System.Text.Json;
using TayOs.Testing.Fakes;
using TayOs.Testing.Plugin;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class AgentDefinitionReviewRunTests
{
    private const string Proposals = """
        {"proposals":[
          {"field":"instructions","subagent":"","reason":"Bound the result.","replacement":"Summarize the feed in three bullets."},
          {"field":"tools","subagent":"","reason":"Add mail.","replacement":"tayos.mail"}],
         "notes":["Add a calendar source."]}
        """;

    [Fact]
    public async Task RequestingAReviewQueuesItWithOnlyItsIdAndKeepsItFromOtherOwners()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var test = new AgentUnitHost { Sources = new(owner, new AgentFeedResource(Guid.NewGuid())) };
        await using var host = test.Build();
        var (alice, jobs) = await test.OpenAsync(host, ownerId: owner);
        var (bob, _) = await test.OpenAsync(host);
        var draft = await DraftAsync(alice);

        // Act
        var review = await alice.Agents.PrivateAgents.ReviewAsync(draft, true, default);

        // Assert
        Assert.Equal(WorkItemStatus.Queued, review.Progress.Status);
        using (var payload = JsonDocument.Parse(jobs.Payload(review.Id)!))
        {
            Assert.Equal("ReviewId", Assert.Single(payload.RootElement.EnumerateObject()).Name);
        }
        Assert.Null(await bob.Agents.PrivateAgents.ReadReviewAsync(review.Id, default));
        Assert.Empty((await alice.Agents.History.ListAsync(null, default)).Runs);
    }

    [Fact]
    public async Task AReviewSendsOnlyTheDraftsTextAndSourceLabelsAndShowsItsValidProposals()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var sources = new TestSources(owner, new AgentFeedResource(Guid.NewGuid()));
        var chat = new ScriptedChatClient(Proposals);
        var test = new AgentUnitHost { Sources = sources };
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var draft = await DraftAsync(user);
        var review = await user.Agents.PrivateAgents.ReviewAsync(draft, true, default);
        sources.Resolutions.Clear();

        // Act
        await jobs.RunAsync(review.Id);

        // Assert
        var read = (await user.Agents.PrivateAgents.ReadReviewAsync(review.Id, default))!;
        Assert.Equal((WorkItemStatus.Completed, null), (read.Progress.Status, read.Error));
        Assert.Equal((draft.Title, draft.Instructions, draft.Tools.Single()),
            (read.Reviewed.Title, read.Reviewed.Instructions, read.Reviewed.Tools.Single()));
        Assert.Equal([new PrivateAgentProposal(PrivateAgentReviewField.Instructions, null, "Bound the result.",
            "Summarize the feed.", "Summarize the feed in three bullets.")], read.Proposals);
        Assert.Equal(["Add a calendar source."], read.Notes);
        var (messages, options) = Assert.Single(chat.Runs);
        Assert.Null(options!.Tools);
        var prompt = Assert.Single(messages).Text;
        Assert.Contains("Summarize the feed.", prompt, StringComparison.Ordinal);
        Assert.Contains("Synthetic source", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain(draft.Tools.Single().Source!, prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic excerpt", prompt, StringComparison.Ordinal);
        Assert.Empty(sources.Resolutions);
        Assert.Empty(sources.Reads);
    }

    [Fact]
    public async Task AReviewReplyThatFailsValidationIsShownAsFailedWithoutProposals()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var test = new AgentUnitHost { Sources = new(owner, new AgentFeedResource(Guid.NewGuid())) };
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, new ScriptedChatClient("Here is a better version of your instructions."), owner);
        var review = await user.Agents.PrivateAgents.ReviewAsync(await DraftAsync(user), true, default);

        // Act
        await jobs.RunAsync(review.Id);

        // Assert
        var failed = (await user.Agents.PrivateAgents.ReadReviewAsync(review.Id, default))!;
        Assert.Equal(WorkItemStatus.Failed, failed.Progress.Status);
        Assert.Contains("didn't pass validation", failed.Error, StringComparison.Ordinal);
        Assert.Empty(failed.Proposals);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task AReviewNeedsTheOwnersApprovalAndHostedInference(bool approved, bool allowHostedInference)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var test = new AgentUnitHost { Sources = new(owner, new AgentFeedResource(Guid.NewGuid())), AllowHostedInference = allowHostedInference };
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, ownerId: owner);
        var draft = await DraftAsync(user);

        // Act
        var error = await Record.ExceptionAsync(() => user.Agents.PrivateAgents.ReviewAsync(draft, approved, default));

        // Assert
        Assert.IsType<PrivateAgentException>(error);
        Assert.Empty(jobs.Requests);
    }

    private static async Task<PrivateAgentDraft> DraftAsync(TayOsTestHost.OpenedUser user)
    {
        var source = (await user.Agents.PrivateAgents.LoadAsync(default)).Tools.Single(tool => tool.Id == TestAgentTools.Feed)
            .Options.Single().Value;
        return new(null, null, "Brief", "Summarize the feed.", [new(TestAgentTools.Feed, true, source)]);
    }
}
