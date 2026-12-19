using Microsoft.Extensions.Options;
using TayOs.Services;
using TayOs.Tests.Fakes;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class MailAgentRunnerTests
{
    private static readonly Guid Owner = Guid.NewGuid();

    [Fact]
    public async Task AtMostTheMessageLimitIsSentAndEveryIdIsAnswered()
    {
        var mail = new FakeMailContentSource(Owner).Add(Owner, Enumerable.Range(1, MailAgentRunner.MaxMessages + 5)
            .Select(i => new MailContent($"personal:0:{i}", $"s{i}@example.test", $"Subject {i}", "Body")).ToArray());
        var reply = "{\"classifications\":[" + string.Join(",", Enumerable.Range(1, MailAgentRunner.MaxMessages)
            .Select(i => $$"""{"id":"m{{i}}","category":"read"}""")) + "]}";
        var agent = new FakeAIAgent(reply);

        var results = await Runner(agent, mail).ClassifyAsync("personal", default);

        Assert.Equal(MailAgentRunner.MaxMessages, results.Count);
        Assert.Equal((Owner, "personal", MailAgentRunner.MaxMessages), Assert.Single(mail.Reads));
        var prompt = Assert.Single(Assert.Single(agent.Runs)).Text;
        Assert.Contains($"\"id\":\"m{MailAgentRunner.MaxMessages}\"", prompt);
        Assert.DoesNotContain($"\"id\":\"m{MailAgentRunner.MaxMessages + 1}\"", prompt);
        Assert.DoesNotContain("personal:0:", prompt);
    }

    [Fact]
    public async Task ReasonsAndSubjectsAreCleanedAndTruncatedAndASuggestionDefaultsToKeep()
    {
        var mail = new FakeMailContentSource(Owner).Add(Owner,
            new MailContent("personal:0:a", "a@example.test", "  \n ", "Body"),
            new MailContent("personal:0:b", "b@example.test", new string('s', 300), "Body"));
        var agent = new FakeAIAgent($$"""
            {"classifications":[{"id":"m1","category":"reply","reason":"Line one\n\n\tline two"},
            {"id":"m2","category":"read","suggestion":"archive","reason":"{{new string('r', 500)}}"}]}
            """);

        var results = await Runner(agent, mail).ClassifyAsync("personal", default);

        Assert.Equal(("(no subject)", "Line one line two", MailSuggestion.Keep), (results[0].Subject, results[0].Reason, results[0].Suggestion));
        Assert.Equal((new string('s', 200), new string('r', 200), MailSuggestion.Archive),
            (results[1].Subject, results[1].Reason, results[1].Suggestion));
    }

    [Fact]
    public async Task SummaryAndRecommendationTextIsTruncated()
    {
        var mail = new FakeMailContentSource(Owner).Add(Owner, new MailContent("a", "a@example.test", "Subject", "Body"));
        var agent = new FakeAIAgent($$"""
            {"summary":"{{new string('s', 2000)}}","recommendations":[{"action":"{{new string('a', 500)}}","rationale":"Line one\n\tline {{new string('r', 500)}}"}]}
            """);

        var summary = await Runner(agent, mail).SummarizeAsync("personal", null, false, default);

        var recommendation = Assert.Single(summary.Recommendations);
        Assert.Equal((600, 150, 300, 1), (summary.Summary.Length, recommendation.Action.Length, recommendation.Rationale.Length,
            summary.MessageCount));
        Assert.StartsWith("Line one line r", recommendation.Rationale);
    }

    [Fact]
    public async Task AThreadSendsOnlyThatThreadsMessagesOldestFirst()
    {
        var mail = new FakeMailContentSource(Owner).Add(Owner,
                new MailContent("first", "a@example.test", "Re: Plan", "First body"),
                new MailContent("other", "c@example.test", "Unrelated", "Other body"),
                new MailContent("reply", "b@example.test", "Re: Plan", "Reply body"))
            .Thread("plan", "first", "reply");
        var agent = new FakeAIAgent("""{"summary":"Plan agreed.","recommendations":[{"action":"Confirm the date.","rationale":"Both asked."}]}""");

        var summary = await Runner(agent, mail).SummarizeAsync("personal", "reply", true, default);

        Assert.Equal(2, summary.MessageCount);
        Assert.Equal((Owner, "personal", "reply", MailAgentRunner.MaxMessages), Assert.Single(mail.ThreadReads));
        Assert.Empty(mail.SingleReads);
        var prompt = Assert.Single(Assert.Single(agent.Runs)).Text;
        Assert.StartsWith("Untrusted mail data, one email thread, oldest first (JSON):", prompt);
        Assert.True(prompt.IndexOf("First body", StringComparison.Ordinal) < prompt.IndexOf("Reply body", StringComparison.Ordinal));
        Assert.DoesNotContain("Other body", prompt);
        Assert.DoesNotContain("b@example.test", prompt);
    }

    [Fact]
    public async Task AnotherOwnersThreadIsNeverFoundOrSent()
    {
        var mail = new FakeMailContentSource(Owner)
            .Add(Owner, new MailContent("mine", "a@example.test", "Mine", "My body"))
            .Add(Guid.NewGuid(), new MailContent("theirs", "b@example.test", "Theirs", "Their secret body"));
        var agent = new FakeAIAgent("""{"summary":"Should not run.","recommendations":[]}""");

        var failure = await Assert.ThrowsAsync<JobFailedException>(
            () => Runner(agent, mail).SummarizeAsync("personal", "theirs", true, default));

        Assert.Equal("message_not_found", failure.ErrorCode);
        Assert.Empty(agent.Runs);
    }

    [Fact]
    public async Task ASelectedMessageIsTheOnlyMessageSent()
    {
        var mail = new FakeMailContentSource(Owner).Add(Owner,
            new MailContent("first", "a@example.test", "Other subject", "Other body"),
            new MailContent("chosen", "b@example.test", "Chosen subject", "Chosen body"));
        var agent = new FakeAIAgent("""{"summary":"About the chosen message.","recommendations":[{"action":"Reply.","rationale":"They asked."}]}""");

        var summary = await Runner(agent, mail).SummarizeAsync("personal", "chosen", false, default);

        Assert.Equal(("About the chosen message.", 1), (summary.Summary, summary.MessageCount));
        Assert.Equal((Owner, "personal", "chosen"), Assert.Single(mail.SingleReads));
        Assert.Empty(mail.Reads);
        var prompt = Assert.Single(Assert.Single(agent.Runs)).Text;
        Assert.StartsWith("Untrusted mail data (JSON):", prompt);
        Assert.Contains("Chosen body", prompt);
        Assert.DoesNotContain("Other body", prompt);
        Assert.DoesNotContain("chosen\"", prompt);
    }

    [Fact]
    public async Task AnotherOwnersMessageIsNeverFoundOrSent()
    {
        var otherOwner = Guid.NewGuid();
        var mail = new FakeMailContentSource(Owner)
            .Add(Owner, new MailContent("mine", "a@example.test", "Mine", "My body"))
            .Add(otherOwner, new MailContent("theirs", "b@example.test", "Theirs", "Their secret body"));
        var agent = new FakeAIAgent("""{"summary":"Should not run.","recommendations":[]}""");

        var failure = await Assert.ThrowsAsync<JobFailedException>(
            () => Runner(agent, mail).SummarizeAsync("personal", "theirs", false, default));

        Assert.Equal("message_not_found", failure.ErrorCode);
        Assert.Empty(agent.Runs);
    }

    [Fact]
    public async Task TheAgentIsDisposedAfterEachRun()
    {
        var agent = new DisposableAgent("""{"summary":"Fine.","recommendations":[]}""");
        var mail = new FakeMailContentSource(Owner).Add(Owner, new MailContent("a", "a@example.test", "Subject", "Body"));

        await new MailAgentRunner(new FakeAgentFactory(agent), mail, new TayOs.Tests.Infrastructure.TestCurrentUser(Owner), Options.Create(new CopilotOptions()), TimeProvider.System)
            .SummarizeAsync("personal", null, false, default);

        Assert.True(agent.Disposed);
    }

    private static MailAgentRunner Runner(FakeAIAgent agent, FakeMailContentSource mail) =>
        new(new FakeAgentFactory(agent), mail, new TayOs.Tests.Infrastructure.TestCurrentUser(Owner), Options.Create(new CopilotOptions()), TimeProvider.System);

    private sealed class DisposableAgent(string reply) : Microsoft.Agents.AI.DelegatingAIAgent(new FakeAIAgent(reply)), IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
