using Microsoft.Agents.AI;
using TayOs.Models;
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
        // Arrange
        var mail = new FakeMailContentSource(Owner).Add(Owner, Enumerable.Range(1, MessageThreadLimits.MaxMessages + 5)
            .Select(i => new MailContent($"personal:0:{i}", $"s{i}@example.test", $"Subject {i}", "Body")).ToArray());
        var reply = "{\"classifications\":[" + string.Join(",", Enumerable.Range(1, MessageThreadLimits.MaxMessages)
            .Select(i => $$"""{"id":"m{{i}}","category":"read"}""")) + "]}";
        var agent = new FakeAIAgent(reply);

        // Act
        var results = await ClassifyAsync(agent, mail);

        // Assert
        Assert.Equal(MessageThreadLimits.MaxMessages, results.Count);
        Assert.Equal((Owner, "personal", MessageThreadLimits.MaxMessages), Assert.Single(mail.Reads));
        var prompt = Assert.Single(Assert.Single(agent.Runs)).Text;
        Assert.Contains($"\"id\":\"m{MessageThreadLimits.MaxMessages}\"", prompt);
        Assert.DoesNotContain($"\"id\":\"m{MessageThreadLimits.MaxMessages + 1}\"", prompt);
        Assert.DoesNotContain("personal:0:", prompt);
    }

    [Fact]
    public async Task ReasonsAndSubjectsAreCleanedAndTruncatedAndASuggestionDefaultsToKeep()
    {
        // Arrange
        var mail = new FakeMailContentSource(Owner).Add(Owner,
            new MailContent("personal:0:a", "a@example.test", "  \n ", "Body"),
            new MailContent("personal:0:b", "b@example.test", new string('s', 300), "Body"));
        var agent = new FakeAIAgent($$"""
            {"classifications":[{"id":"m1","category":"reply","reason":"Line one\n\n\tline two"},
            {"id":"m2","category":"read","suggestion":"archive","reason":"{{new string('r', 500)}}"}]}
            """);

        // Act
        var results = await ClassifyAsync(agent, mail);

        // Assert
        Assert.Equal(("(no subject)", "Line one line two", MailSuggestion.Keep), (results[0].Subject, results[0].Reason, results[0].Suggestion));
        Assert.Equal((new string('s', 200), new string('r', 200), MailSuggestion.Archive),
            (results[1].Subject, results[1].Reason, results[1].Suggestion));
    }

    [Fact]
    public async Task SummaryAndRecommendationTextIsTruncated()
    {
        // Arrange
        var mail = new FakeMailContentSource(Owner).Add(Owner, new MailContent("a", "a@example.test", "Subject", "Body"));
        var agent = new FakeAIAgent($$"""
            {"summary":"{{new string('s', 2000)}}","recommendations":[{"action":"{{new string('a', 500)}}","rationale":"Line one\n\tline {{new string('r', 500)}}"}]}
            """);

        // Act
        var summary = await SummarizeAsync(agent, mail, null, false);

        // Assert
        var recommendation = Assert.Single(summary.Result.Recommendations);
        Assert.Equal((600, 150, 300), (Assert.Single(summary.Result.Summaries).Value.Length, recommendation.Title.Length,
            recommendation.Description!.Length));
        Assert.Equal("Summarized 1 messages.", summary.Message);
        Assert.StartsWith("Line one line r", recommendation.Description);
    }

    [Fact]
    public async Task AThreadSendsOnlyThatThreadsMessagesOldestFirst()
    {
        // Arrange
        var mail = new FakeMailContentSource(Owner).Add(Owner,
                new MailContent("first", "a@example.test", "Re: Plan", "First body"),
                new MailContent("other", "c@example.test", "Unrelated", "Other body"),
                new MailContent("reply", "b@example.test", "Re: Plan", "Reply body"))
            .Thread("plan", "first", "reply");
        var agent = new FakeAIAgent("""{"summary":"Plan agreed.","recommendations":[{"action":"Confirm the date.","rationale":"Both asked."}]}""");

        // Act
        var summary = await SummarizeAsync(agent, mail, "reply", true);

        // Assert
        Assert.Equal("Summarized a thread of 2 messages.", summary.Message);
        Assert.Equal((Owner, "personal", "reply", MessageThreadLimits.MaxMessages), Assert.Single(mail.ThreadReads));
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
        // Arrange
        var mail = new FakeMailContentSource(Owner)
            .Add(Owner, new MailContent("mine", "a@example.test", "Mine", "My body"))
            .Add(Guid.NewGuid(), new MailContent("theirs", "b@example.test", "Theirs", "Their secret body"));
        var agent = new FakeAIAgent("""{"summary":"Should not run.","recommendations":[]}""");

        // Act
        var failure = await Assert.ThrowsAsync<JobFailedException>(
            () => SummarizeAsync(agent, mail, "theirs", true));

        // Assert
        Assert.Equal("message_not_found", failure.ErrorCode);
        Assert.Empty(agent.Runs);
    }

    [Fact]
    public async Task ASelectedMessageIsTheOnlyMessageSent()
    {
        // Arrange
        var mail = new FakeMailContentSource(Owner).Add(Owner,
            new MailContent("first", "a@example.test", "Other subject", "Other body"),
            new MailContent("chosen", "b@example.test", "Chosen subject", "Chosen body"));
        var agent = new FakeAIAgent("""{"summary":"About the chosen message.","recommendations":[{"action":"Reply.","rationale":"They asked."}]}""");

        // Act
        var summary = await SummarizeAsync(agent, mail, "chosen", false);

        // Assert
        Assert.Equal(("About the chosen message.", "Summarized the selected message."),
            (Assert.Single(summary.Result.Summaries).Value, summary.Message));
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
        // Arrange
        var otherOwner = Guid.NewGuid();
        var mail = new FakeMailContentSource(Owner)
            .Add(Owner, new MailContent("mine", "a@example.test", "Mine", "My body"))
            .Add(otherOwner, new MailContent("theirs", "b@example.test", "Theirs", "Their secret body"));
        var agent = new FakeAIAgent("""{"summary":"Should not run.","recommendations":[]}""");

        // Act
        var failure = await Assert.ThrowsAsync<JobFailedException>(
            () => SummarizeAsync(agent, mail, "theirs", false));

        // Assert
        Assert.Equal("message_not_found", failure.ErrorCode);
        Assert.Empty(agent.Runs);
    }

    [Fact]
    public async Task TheAgentIsDisposedAfterEachRun()
    {
        // Arrange
        var agent = new DisposableAgent("""{"summary":"Fine.","recommendations":[]}""");
        var mail = new FakeMailContentSource(Owner).Add(Owner, new MailContent("a", "a@example.test", "Subject", "Body"));

        // Act
        await SummarizeAsync(agent, mail, null, false);

        // Assert
        Assert.True(agent.Disposed);
    }

    private static async Task<IReadOnlyList<MailClassification>> ClassifyAsync(AIAgent agent, FakeMailContentSource mail)
    {
        var saved = new MailJobHost.RecordingClassifications();
        await MailJobHost.ForAgent(Owner, agent, mail, saved).RunJobAsync(MailJobKinds.ClassifyMessages,
            new DashboardJobPayload("mail", "Classify", null), MailJobHost.Execution(Owner, MailJobKinds.ClassifyMessages), default);
        return saved.Saves.Single().Results;
    }

    private static Task<JobOutcome> SummarizeAsync(AIAgent agent, FakeMailContentSource mail, string? messageId, bool thread) =>
        MailJobHost.ForAgent(Owner, agent, mail).RunJobAsync(MailJobKinds.SummarizeMessages,
            new DashboardJobPayload("mail", "Summarize", null, messageId, thread),
            MailJobHost.Execution(Owner, MailJobKinds.SummarizeMessages), default);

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
