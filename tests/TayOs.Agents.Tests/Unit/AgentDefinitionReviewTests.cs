using System.Text.Json;
using TayOs.Models;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class AgentDefinitionReviewTests
{
    private static readonly AgentReviewText Text = new("Morning brief", "Summarize my feed.\nKeep it short.", false,
        ["Feed reader (Public feed): Example news, required"], [new("Mail triage", "Sorts mail.")]);

    [Fact]
    public void AdmissionReadsTheApprovedDraftAndItsText()
    {
        var input = Input();

        var admitted = AgentDefinitionReviewAdmission.Read(Request(input));

        Assert.Equal(input.ReviewId, admitted.ReviewId);
        Assert.Equal(JsonSerializer.Serialize(input), JsonSerializer.Serialize(admitted));
    }

    [Fact]
    public void AdmissionRejectsUnapprovedMismatchedOrOtherVersionInputs()
    {
        var input = Input();
        Assert.Throws<ArgumentException>(() => AgentDefinitionReviewAdmission.Read(Request(input with { HostedInferenceApproved = false })));
        Assert.Throws<ArgumentException>(() => AgentDefinitionReviewAdmission.Read(Request(input with
        {
            Draft = input.Draft with { Instructions = "Something the owner didn't approve." }
        })));
        Assert.Throws<ArgumentException>(() => AgentDefinitionReviewAdmission.Read(Request(input with
        {
            Draft = input.Draft with { Subagents = [new("Mail triage", "Sends mail.", "private:0123", "2")] }
        })));
        Assert.Throws<ArgumentException>(() => AgentDefinitionReviewAdmission.Read(Request(input with { PromptVersion = "agent-definition-review/0" })));
        Assert.Throws<ArgumentException>(() => AgentDefinitionReviewAdmission.Read(Request(input with
        {
            Text = input.Text with { Instructions = new('x', 16_001) },
            Draft = input.Draft with { Instructions = new('x', 16_001) }
        })));
        Assert.Throws<ArgumentException>(() => AgentDefinitionReviewAdmission.Read(
            new TabWorkRequest("request", "agents", "Review", Detail: "{not json")));
    }

    [Fact]
    public void ValidRepliesKeepBoundedProposalsAndNotes()
    {
        var result = AgentDefinitionReviewer.Read("""
            ```json
            {"proposals":[
              {"field":"title","subagent":"","reason":"Say  what it\u0007 reads.","replacement":"Morning feed brief"},
              {"field":"instructions","subagent":"","reason":"Bound the output.","replacement":"Summarize my feed.\r\nUse at most five bullets.\u0000\n"},
              {"field":"subagentDescription","subagent":"Mail triage","reason":"Be specific.","replacement":"Sorts unread Inbox mail by urgency."}],
             "notes":["Add a calendar source.","Add a calendar source.","", "1","2","3","4","5"]}
            ```
            """, Text);

        Assert.NotNull(result);
        Assert.Equal(
        [
            new("title", null, "Say what it reads.", "Morning feed brief"),
            new("instructions", null, "Bound the output.", "Summarize my feed.\nUse at most five bullets."),
            new("subagentDescription", "Mail triage", "Be specific.", "Sorts unread Inbox mail by urgency.")
        ], result.Proposals);
        Assert.Equal(["Add a calendar source.", "1", "2", "3", "4"], result.Notes);
    }

    [Fact]
    public void OutOfScopeOrOversizedProposalsAreDiscarded()
    {
        var instructions = new string('y', 16_001);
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
                new { field = "instructions", subagent = "", reason = "Too long.", replacement = instructions },
                new { field = "instructions", subagent = "", reason = "", replacement = "No reason." },
                new { field = "instructions", subagent = "", reason = "No change.", replacement = Text.Instructions },
                new { field = "instructions", subagent = "", reason = "Blank.", replacement = " \n " },
            }.Append(new Dictionary<string, object>
            {
                ["field"] = "title", ["subagent"] = "", ["reason"] = "Extra.", ["replacement"] = "Extra", ["tools"] = new[] { "tayos.mail" }
            }).Append(new { field = "title", subagent = "", reason = "Kept.", replacement = "Kept title" })
              .Append(new { field = "title", subagent = "", reason = "Second title.", replacement = "Second" }),
            notes = Array.Empty<string>()
        });

        var result = AgentDefinitionReviewer.Read(reply, Text);

        Assert.Equal([new AgentReviewProposal("title", null, "Kept.", "Kept title")], result!.Proposals);
    }

    [Fact]
    public void OversizedReplacementsAreDiscardedRatherThanTruncated()
    {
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

        Assert.Empty(AgentDefinitionReviewer.Read(reply, Text)!.Proposals);
    }

    [Fact]
    public void AtMostTenProposalsAreKept()
    {
        var subagents = Enumerable.Range(0, 12).Select(index => new AgentReviewSubagent($"Agent {index}", "Old.")).ToArray();
        var reply = JsonSerializer.Serialize(new
        {
            proposals = subagents.Select(subagent => new
            {
                field = "subagentDescription", subagent = subagent.Name, reason = "Clearer.", replacement = "New."
            }),
            notes = Array.Empty<string>()
        });

        Assert.Equal(10, AgentDefinitionReviewer.Read(reply, Text with { Subagents = subagents })!.Proposals.Length);
    }

    [Theory]
    [InlineData("Here are my thoughts.")]
    [InlineData("[]")]
    [InlineData("""{"proposals":[]}""")]
    [InlineData("""{"proposals":{},"notes":[]}""")]
    [InlineData("""{"proposals":[],"notes":[]""")]
    public void InvalidRepliesAreRejected(string reply)
    {
        Assert.Null(AgentDefinitionReviewer.Read(reply, Text));
        Assert.Null(AgentDefinitionReviewer.Read(new string(' ', AgentDefinitionReviewer.MaxReplyLength) + "{}", Text));
    }

    [Fact]
    public void SavedResultsAreValidatedAgainTheReviewedText()
    {
        var saved = new AgentReviewResult(
        [
            new("instructions", null, "Clearer.", "Summarize my feed in three bullets."),
            new("tools", null, "Add mail.", "tayos.mail"),
            new("title", null, "Same.", Text.Title)
        ], ["Note"]);

        var result = AgentDefinitionReviewer.Validate(saved, Text);

        Assert.Equal([saved.Proposals[0]], result.Proposals);
        Assert.Equal(["Note"], result.Notes);
    }

    [Fact]
    public void TheMessageHoldsOnlyTheDraftsText()
    {
        using var message = JsonDocument.Parse(AgentDefinitionReviewer.Message(Text)[AgentDefinitionReviewer.Message(Text).IndexOf('{')..]);

        Assert.Equal(["title", "instructions", "resultFormat", "tools", "subagents"],
            message.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.Equal("text", message.RootElement.GetProperty("resultFormat").GetString());
        Assert.Equal(Text.Tools[0], message.RootElement.GetProperty("tools")[0].GetString());
    }

    private static AgentReviewInput Input() => new(Guid.NewGuid(), AgentDefinitionReviewer.PromptVersion,
        new(null, null, Text.Title, Text.Instructions, [new("plugin.feed", true, "feed-1")])
        {
            Subagents = [new("Mail triage", "Sorts mail.", "private:0123", "2")]
        }, Text, true);

    private static TabWorkRequest Request(AgentReviewInput input) =>
        new("request", "agents", "Review agent definition", Detail: JsonSerializer.Serialize(input), Kind: AgentJobKinds.ReviewDefinition);
}
