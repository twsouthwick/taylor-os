using Microsoft.Extensions.Options;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Fakes;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class InboxTriageInferenceTests
{
    [Fact]
    public void ConversationHtmlKeepsVisibleTextAndDiscardsEmbeddedCode()
    {
        var text = InboxConversationReader.HtmlText(
            "<p>Inbox reply</p><img src='https://example.test/tracker'><script>Hidden text</script>");

        Assert.Equal("Inbox reply", text.Trim());
    }

    private const string Tail = "Sign the revised lease on Friday";
    private static readonly DateTimeOffset Sent = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ReducesEveryChunkAndKeepsLateActionsForTheRightInboxMessage()
    {
        var messages = new ConversationMessage[]
        {
            new("sent-provider-id", Sent, "Owner", "Lease", "We started the lease review."),
            new("reply-provider-id", Sent.AddHours(1), "Lawyer", "Lease", new string('a', 35_000) + Tail),
            new("inbox-provider-id", Sent.AddHours(2), "Building manager", "Lease", "For your information: the office is open.")
        };
        var replies = Enumerable.Repeat<object>("""{"covered":["p1"],"notes":"Lease background."}""", 8).ToList();
        replies.Add("""{"covered":["p1"],"notes":"m2: Sign the revised lease on Friday."}""");
        replies.Add("""{"covered":["p1"],"notes":"m3: The office is open."}""");
        replies.Add("""{"covered":["p1","p2","p3","p4","p5","p6"],"notes":"The first six parts give the lease background."}""");
        replies.Add("""{"covered":["p1","p2","p3","p4"],"notes":"m2: Sign the revised lease on Friday; m3: office information only."}""");
        replies.Add("""
            {"summary":"Review concluded with a signature request.",
             "messages":[{"id":"m2","category":"needs_you","why":"The lawyer asked you to sign.","actions":["Sign the revised lease on Friday"]},
                         {"id":"m3","category":"fyi","why":"","actions":[]}]}
            """);
        var agent = new FakeAIAgent([.. replies]);
        var runner = new InboxTriageInference(new FakeAgentFactory(agent), Options.Create(new CopilotOptions()), TimeProvider.System);
        TriageTarget[] targets = [new("reply-provider-id", 2, null), new("inbox-provider-id", 0, null)];
        var hash = runner.Fingerprint(messages, targets);

        var result = await runner.SummarizeAsync(Guid.NewGuid(), Guid.NewGuid(), hash, messages, targets,
            _ => Task.CompletedTask, default);

        Assert.Equal(Tail, Assert.Single(result["reply-provider-id"].Actions));
        Assert.Equal(BriefingSection.Fyi, result["inbox-provider-id"].Section);
        Assert.Empty(result["inbox-provider-id"].Actions);
        var prompts = agent.Runs.Select(run => Assert.Single(run).Text!).ToArray();
        Assert.Contains("We started the lease review.", prompts[0]);
        Assert.Contains(Tail, prompts[8]);
        Assert.Contains("the office is open", prompts[9]);
        Assert.Contains(Tail, prompts[^2]);
        Assert.Contains(Tail, prompts[^1]);
        Assert.All(prompts, prompt => Assert.DoesNotContain("-provider-id", prompt));
        Assert.NotEqual(hash, runner.Fingerprint([messages[0] with { Body = "An archived message changed." }, .. messages.Skip(1)], targets));
    }

    [Fact]
    public async Task ChecksConsentJustBeforeDispatchAndRejectsInventedTargets()
    {
        ConversationMessage[] messages = [new("real", Sent, "", "", "Contents")];
        TriageTarget[] targets = [new("real", 0, null)];
        var agent = new FakeAIAgent("""{"summary":"Summary","messages":[{"id":"m2","category":"fyi","why":"","actions":[]}]}""");
        var factory = new FakeAgentFactory(agent);
        var runner = new InboxTriageInference(factory, Options.Create(new CopilotOptions()), TimeProvider.System);
        var hash = runner.Fingerprint(messages, targets);
        await Assert.ThrowsAsync<InboxTriageSupersededException>(() => runner.SummarizeAsync(Guid.NewGuid(), Guid.NewGuid(),
            hash, messages, targets, _ => factory.Requests.Count == 0 ? Task.CompletedTask
                : Task.FromException(new InboxTriageSupersededException()), default));
        Assert.Empty(agent.Runs);
        var ex = await Assert.ThrowsAsync<JobFailedException>(() => runner.SummarizeAsync(Guid.NewGuid(), Guid.NewGuid(),
            hash, messages, targets, _ => Task.CompletedTask, default));
        Assert.Equal("invalid_ai_output", ex.ErrorCode);
    }
}
