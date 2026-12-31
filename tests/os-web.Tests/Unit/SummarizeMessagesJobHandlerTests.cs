using TayOs.Cards;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Fakes;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class SummarizeMessagesJobHandlerTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly DashboardJobPayload Payload = new("mail", "Summarize Inbox", null);

    [Fact]
    public async Task RecommendationsBecomeSuggestedNextStepsWithTheirRationale()
    {
        // Arrange
        var mail = new FakeMailContentSource(Owner).Add(Owner, new MailContent("a", "a@example.test", "Invoice", "Pay by Friday."));
        var agent = new FakeAIAgent("""
            {"summary":"One invoice.","recommendations":[{"action":"Pay invoice","rationale":"Due Friday."},{"action":"Reply to Sam","rationale":"Sam asked for a receipt."}]}
            """);

        // Act
        var outcome = await Handler(agent, mail).RunAsync(Payload, Execution(), default);

        // Assert
        var summary = Assert.Single(outcome.Result.Summaries);
        Assert.Equal(("Summarize Inbox", "One invoice.", null, "mail"),
            (summary.Title, summary.Value, summary.Description, summary.Source));
        Assert.Equal([("Pay invoice", "Due Friday.", 1, "mail"), ("Reply to Sam", "Sam asked for a receipt.", 1, "mail")],
            outcome.Result.Recommendations.Select(item => (item.Title, item.Description, item.Priority, item.Source)));
        Assert.Equal("Summarized 1 messages.", outcome.Message);
    }

    [Fact]
    public async Task ASelectedThreadIsReadFromThePayload()
    {
        // Arrange
        var mail = new FakeMailContentSource(Owner).Add(Owner,
                new MailContent("a", "a@example.test", "Plan", "First."), new MailContent("b", "b@example.test", "Re: Plan", "Second."))
            .Thread("plan", "a", "b");
        var agent = new FakeAIAgent("""{"summary":"Plan agreed.","recommendations":[]}""");

        // Act
        var outcome = await Handler(agent, mail).RunAsync(Payload with { MessageId = "b", Thread = true }, Execution(), default);

        // Assert
        Assert.Equal((Owner, "personal", "b", MessageThreadLimits.MaxMessages), Assert.Single(mail.ThreadReads));
        Assert.Equal("Summarized a thread of 2 messages.", outcome.Message);
    }

    [Fact]
    public async Task ASelectedMessageSummaryIsSavedAsACardWithWhoIsAskingWhatAndWhen()
    {
        // Arrange
        var mail = new FakeMailContentSource(Owner).Add(Owner,
            new MailContent("a", "Alice Example <alice@example.test>", "Contract", "Please sign by Friday."));
        var agent = new FakeAIAgent("""
            {"summary":"Alice needs the contract signed.","ask":"Sign the contract","due":"Friday","recommendations":[{"action":"Sign it","rationale":"Due Friday."}]}
            """);

        // Act
        var outcome = await Handler(agent, mail).RunAsync(Payload with { MessageId = "a" }, Execution(), default);

        // Assert
        var card = Assert.IsType<CardParseResult.Success>(CardParser.Parse(outcome.Result.CardJson!)).Card;
        Assert.Equal("Alice needs the contract signed.", Assert.IsType<TextBlock>(card.Body[0]).Text);
        Assert.Equal([new Fact("From", "Alice Example"), new Fact("Asks", "Sign the contract"), new Fact("Due", "Friday")],
            Assert.IsType<FactSet>(card.Body[1]).Facts.ToArray());
        Assert.DoesNotContain(card.Body, element => element is ActionSet);
        // The plain summary and suggestions stay, so a result whose card can't be shown still reads as before.
        Assert.Equal("Alice needs the contract signed.", Assert.Single(outcome.Result.Summaries).Value);
        Assert.Equal("Sign it", Assert.Single(outcome.Result.Recommendations).Title);
        // The sender's name is shown to the owner but never sent to Copilot.
        Assert.DoesNotContain("Alice", string.Join("\n", Assert.Single(agent.Runs).Select(message => message.Text)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"summary":"One invoice.","recommendations":[]}""")]
    [InlineData("""{"summary":"Pay <b>now</b>.","ask":"Pay","due":"Friday","recommendations":[]}""")]
    public async Task ASummaryWithoutFactsOrWithTextACardCannotShowKeepsOnlyThePlainSummary(string reply)
    {
        // Arrange
        var mail = new FakeMailContentSource(Owner).Add(Owner, new MailContent("a", "a@example.test", "Invoice", "Pay by Friday."));

        // Act
        var outcome = await Handler(new FakeAIAgent(reply), mail).RunAsync(Payload, Execution(), default);

        // Assert
        Assert.Null(outcome.Result.CardJson);
        Assert.Single(outcome.Result.Summaries);
    }

    [Fact]
    public async Task AnEmptyInboxIsSummarizedWithoutCopilot()
    {
        // Arrange
        var agent = new FakeAIAgent();

        // Act
        var outcome = await Handler(agent, new FakeMailContentSource(Owner)).RunAsync(Payload, Execution(), default);

        // Assert
        Assert.Equal("No messages to summarize.", outcome.Message);
        Assert.Null(Assert.Single(outcome.Result.Summaries).Description);
        Assert.Empty(agent.Runs);
    }

    private static MailJobHost.Job Handler(FakeAIAgent agent, FakeMailContentSource mail) =>
        new(MailJobHost.ForAgent(Owner, agent, mail), MailJobKinds.SummarizeMessages);

    private static JobContext Execution() => MailJobHost.Execution(Owner, MailJobKinds.SummarizeMessages);
}
