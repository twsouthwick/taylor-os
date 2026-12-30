using System.Text.Json;
using System.Text.Json.Nodes;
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

    [Fact]
    public async Task AnAdmittedReviewKeepsTheApprovedDraftAndItsTextExactly()
    {
        // Arrange
        var (test, host, user, jobs) = await OpenAsync();
        await using var _ = host;

        // Act
        var review = await user.Agents.PrivateAgents.ReviewAsync(await ReviewedDraftAsync(user), true, default);

        // Assert
        var requested = JsonNode.Parse(Assert.Single(jobs.Requests).Detail!);
        Assert.True(JsonNode.DeepEquals(requested, JsonNode.Parse(test.Runs.Get(user.Id, review.Id)!.InputJson!)));
        Assert.Contains("Synthetic source", (string?)requested!["Text"]!["Tools"]![0], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("unapproved")]
    [InlineData("changed instructions")]
    [InlineData("changed subagent")]
    [InlineData("other prompt version")]
    [InlineData("oversized instructions")]
    [InlineData("not json")]
    public async Task ReviewAdmissionRejectsUnapprovedMismatchedOrOtherVersionInputs(string change)
    {
        // Arrange
        var (_, host, user, jobs) = await OpenAsync();
        await using var _ = host;
        await user.Agents.PrivateAgents.ReviewAsync(await ReviewedDraftAsync(user), true, default);
        var request = Assert.Single(jobs.Requests);
        var input = JsonNode.Parse(request.Detail!)!;
        switch (change)
        {
            case "unapproved":
                input["HostedInferenceApproved"] = false;
                break;
            case "changed instructions":
                input["Draft"]!["Instructions"] = "Something the owner didn't approve.";
                break;
            case "changed subagent":
                input["Draft"]!["Subagents"]![0]!["Description"] = "Sends mail.";
                break;
            case "other prompt version":
                input["PromptVersion"] = "agent-definition-review/0";
                break;
            case "oversized instructions":
                input["Draft"]!["Instructions"] = new string('x', 16_001);
                input["Text"]!["Instructions"] = new string('x', 16_001);
                break;
        }
        var detail = change == "not json" ? "{not json" : input.ToJsonString();

        // Act
        var error = await Record.ExceptionAsync(() => jobs.QueueAsync(request with { Id = "edited", Detail = detail }));

        // Assert
        Assert.IsType<ArgumentException>(error);
        Assert.Single(jobs.Queued);
    }

    [Fact]
    public async Task AValidReplyKeepsCleanedProposalsAndAtMostFiveDistinctNotes()
    {
        // Arrange
        var (_, host, user, jobs) = await OpenAsync("""
            ```json
            {"proposals":[
              {"field":"title","subagent":"","reason":"Say  what it\u0007 reads.","replacement":"Morning feed brief"},
              {"field":"instructions","subagent":"","reason":"Bound the output.","replacement":"Summarize my feed.\r\nUse at most five bullets.\u0000\n"},
              {"field":"subagentDescription","subagent":"Mail triage","reason":"Be specific.","replacement":"Sorts unread Inbox mail by urgency."}],
             "notes":["Add a calendar source.","Add a calendar source.","", "1","2","3","4","5"]}
            ```
            """);
        await using var _ = host;
        var review = await user.Agents.PrivateAgents.ReviewAsync(await ReviewedDraftAsync(user), true, default);

        // Act
        await jobs.RunAsync(review.Id);

        // Assert
        var read = (await user.Agents.PrivateAgents.ReadReviewAsync(review.Id, default))!;
        Assert.Equal(
        [
            new PrivateAgentProposal(PrivateAgentReviewField.Title, null, "Say what it reads.", "Morning brief", "Morning feed brief"),
            new PrivateAgentProposal(PrivateAgentReviewField.Instructions, null, "Bound the output.", ReviewedInstructions,
                "Summarize my feed.\nUse at most five bullets."),
            new PrivateAgentProposal(PrivateAgentReviewField.SubagentDescription, "Mail triage", "Be specific.", "Sorts mail.",
                "Sorts unread Inbox mail by urgency.")
        ], read.Proposals);
        Assert.Equal(["Add a calendar source.", "1", "2", "3", "4"], read.Notes);
    }

    [Fact]
    public async Task OutOfScopeUnchangedOrOversizedProposalsAreDiscarded()
    {
        // Arrange
        var reply = JsonSerializer.Serialize(new
        {
            proposals = new object[]
            {
                new { field = "tools", subagent = "", reason = "Add mail.", replacement = "tayos.mail" },
                new { field = "sources", subagent = "", reason = "Use another feed.", replacement = "feed-2" },
                new { field = "subagents", subagent = "", reason = "Add one.", replacement = "Planner" },
                new { field = "approval", subagent = "", reason = "Approve it.", replacement = "true" },
                new { field = "subagentDescription", subagent = "Planner", reason = "Unknown subagent.", replacement = "Plans." },
                new { field = "title", subagent = "Mail triage", reason = "Wrong target.", replacement = "Other" },
                new { field = "title", subagent = "", reason = "Too long.", replacement = new string('t', 161) },
                new { field = "instructions", subagent = "", reason = "Too long.", replacement = new string('y', 16_001) },
                new { field = "instructions", subagent = "", reason = "", replacement = "No reason." },
                new { field = "instructions", subagent = "", reason = "No change.", replacement = ReviewedInstructions },
                new { field = "instructions", subagent = "", reason = "Blank.", replacement = " \n " },
            }.Append(new Dictionary<string, object>
            {
                ["field"] = "title", ["subagent"] = "", ["reason"] = "Extra.", ["replacement"] = "Extra", ["tools"] = new[] { "tayos.mail" }
            }).Append(new { field = "title", subagent = "", reason = "Kept.", replacement = "Kept title" })
              .Append(new { field = "title", subagent = "", reason = "Second title.", replacement = "Second" }),
            notes = Array.Empty<string>()
        });
        var (_, host, user, jobs) = await OpenAsync(reply);
        await using var _ = host;
        var review = await user.Agents.PrivateAgents.ReviewAsync(await ReviewedDraftAsync(user), true, default);

        // Act
        await jobs.RunAsync(review.Id);

        // Assert
        var read = (await user.Agents.PrivateAgents.ReadReviewAsync(review.Id, default))!;
        Assert.Equal([new PrivateAgentProposal(PrivateAgentReviewField.Title, null, "Kept.", "Morning brief", "Kept title")], read.Proposals);
    }

    [Fact]
    public async Task OversizedReplacementsAreDiscardedRatherThanTruncated()
    {
        // Arrange
        var reply = JsonSerializer.Serialize(new
        {
            proposals = new[]
            {
                new { field = "instructions", subagent = "", reason = "Longer.", replacement = new string('i', 16_000) + "\n\nMore." },
                new { field = "title", subagent = "", reason = "Longer.", replacement = new string('t', 160) + " more" },
                new { field = "subagentDescription", subagent = "Mail triage", reason = "Longer.", replacement = new string('d', 512) + " more" }
            },
            notes = Array.Empty<string>()
        });
        var (_, host, user, jobs) = await OpenAsync(reply);
        await using var _ = host;
        var review = await user.Agents.PrivateAgents.ReviewAsync(await ReviewedDraftAsync(user), true, default);

        // Act
        await jobs.RunAsync(review.Id);

        // Assert
        var read = (await user.Agents.PrivateAgents.ReadReviewAsync(review.Id, default))!;
        Assert.Equal(WorkItemStatus.Completed, read.Progress.Status);
        Assert.Empty(read.Proposals);
    }

    [Fact]
    public async Task AtMostTenProposalsAreKept()
    {
        // Arrange
        var names = Enumerable.Range(0, 12).Select(index => $"Agent {index}").ToArray();
        var reply = JsonSerializer.Serialize(new
        {
            proposals = names.Select(name => new { field = "subagentDescription", subagent = name, reason = "Clearer.", replacement = "New." }),
            notes = Array.Empty<string>()
        });
        var (_, host, user, jobs) = await OpenAsync(reply);
        await using var _ = host;
        var draft = await ReviewedDraftAsync(user) with
        {
            Subagents = [.. names.Select(name => new AgentSubagentDraft(name, "Old.", "private:0123", "2"))]
        };
        var review = await user.Agents.PrivateAgents.ReviewAsync(draft, true, default);

        // Act
        await jobs.RunAsync(review.Id);

        // Assert
        var read = (await user.Agents.PrivateAgents.ReadReviewAsync(review.Id, default))!;
        Assert.Equal(names[..10], read.Proposals.Select(proposal => proposal.Subagent));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"proposals":[]}""")]
    [InlineData("""{"proposals":{},"notes":[]}""")]
    [InlineData("""{"proposals":[],"notes":[]""")]
    [InlineData("oversized")]
    public async Task AReplyThatIsntAWholeReviewFailsTheReview(string reply)
    {
        // Arrange
        var (_, host, user, jobs) = await OpenAsync(reply == "oversized" ? new string(' ', 64_000) + "{}" : reply);
        await using var _ = host;
        var review = await user.Agents.PrivateAgents.ReviewAsync(await ReviewedDraftAsync(user), true, default);

        // Act
        await jobs.RunAsync(review.Id);

        // Assert
        var read = (await user.Agents.PrivateAgents.ReadReviewAsync(review.Id, default))!;
        Assert.Equal(WorkItemStatus.Failed, read.Progress.Status);
        Assert.Empty(read.Proposals);
    }

    [Fact]
    public async Task ASavedResultIsValidatedAgainAgainstTheReviewedText()
    {
        // Arrange
        var (test, host, user, jobs) = await OpenAsync("""
            {"proposals":[{"field":"instructions","subagent":"","reason":"Clearer.","replacement":"Summarize my feed in three bullets."}],
             "notes":["Note"]}
            """);
        await using var _ = host;
        var review = await user.Agents.PrivateAgents.ReviewAsync(await ReviewedDraftAsync(user), true, default);
        await jobs.RunAsync(review.Id);
        var saved = JsonNode.Parse((await test.Runs.ReadResultAsync(user, review.Id, default))!)!;
        var proposals = saved["AgentDefinitionReview"]!["Proposals"]!.AsArray();
        proposals.Add(new JsonObject { ["Field"] = "tools", ["Subagent"] = null, ["Reason"] = "Add mail.", ["Replacement"] = "tayos.mail" });
        proposals.Add(new JsonObject { ["Field"] = "title", ["Subagent"] = null, ["Reason"] = "Same.", ["Replacement"] = "Morning brief" });
        test.Runs.Save(user.Id, test.Runs.Get(user.Id, review.Id)!, saved.ToJsonString());

        // Act
        var read = (await user.Agents.PrivateAgents.ReadReviewAsync(review.Id, default))!;

        // Assert
        Assert.Equal([new PrivateAgentProposal(PrivateAgentReviewField.Instructions, null, "Clearer.", ReviewedInstructions,
            "Summarize my feed in three bullets.")], read.Proposals);
        Assert.Equal(["Note"], read.Notes);
    }

    [Fact]
    public async Task TheReviewMessageHoldsOnlyTheDraftsText()
    {
        // Arrange
        var chat = new ScriptedChatClient("""{"proposals":[],"notes":[]}""");
        var (_, host, user, jobs) = await OpenAsync(chat);
        await using var _ = host;
        var review = await user.Agents.PrivateAgents.ReviewAsync(await ReviewedDraftAsync(user), true, default);

        // Act
        await jobs.RunAsync(review.Id);

        // Assert
        var prompt = Assert.Single(Assert.Single(chat.Runs).Messages).Text;
        using var message = JsonDocument.Parse(prompt[prompt.IndexOf('{', StringComparison.Ordinal)..]);
        Assert.Equal(["title", "instructions", "resultFormat", "tools", "subagents"],
            message.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.Equal(("Morning brief", ReviewedInstructions, "text"), (message.RootElement.GetProperty("title").GetString(),
            message.RootElement.GetProperty("instructions").GetString(), message.RootElement.GetProperty("resultFormat").GetString()));
        Assert.Contains("Synthetic source", Assert.Single(message.RootElement.GetProperty("tools").EnumerateArray()).GetString(),
            StringComparison.Ordinal);
    }

    private const string ReviewedInstructions = "Summarize my feed.\nKeep it short.";

    private static Task<(AgentUnitHost Test, TayOsTestHost Host, TayOsTestHost.OpenedUser User, AgentJobs Jobs)> OpenAsync(string reply) =>
        OpenAsync(new ScriptedChatClient(reply));

    private static async Task<(AgentUnitHost Test, TayOsTestHost Host, TayOsTestHost.OpenedUser User, AgentJobs Jobs)> OpenAsync(
        IChatClient? chat = null)
    {
        var owner = Guid.NewGuid();
        var test = new AgentUnitHost { Sources = new(owner, new AgentFeedResource(Guid.NewGuid())) };
        var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        return (test, host, user, jobs);
    }

    private static async Task<PrivateAgentDraft> ReviewedDraftAsync(TayOsTestHost.OpenedUser user) =>
        await DraftAsync(user) with
        {
            Title = "Morning brief",
            Instructions = ReviewedInstructions,
            Subagents = [new AgentSubagentDraft("Mail triage", "Sorts mail.", "private:0123", "2")]
        };

    private static async Task<PrivateAgentDraft> DraftAsync(TayOsTestHost.OpenedUser user)
    {
        var source = (await user.Agents.PrivateAgents.LoadAsync(default)).Tools.Single(tool => tool.Id == TestAgentTools.Feed)
            .Options.Single().Value;
        return new(null, null, "Brief", "Summarize the feed.", [new(TestAgentTools.Feed, true, source)]);
    }
}
