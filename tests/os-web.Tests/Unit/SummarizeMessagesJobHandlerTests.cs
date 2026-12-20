using Microsoft.Extensions.Options;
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
        var mail = new FakeMailContentSource(Owner).Add(Owner, new MailContent("a", "a@example.test", "Invoice", "Pay by Friday."));
        var agent = new FakeAIAgent("""
            {"summary":"One invoice.","recommendations":[{"action":"Pay invoice","rationale":"Due Friday."},{"action":"Reply to Sam","rationale":"Sam asked for a receipt."}]}
            """);

        var outcome = await Handler(agent, mail).RunAsync(Payload, Execution(), default);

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
        var mail = new FakeMailContentSource(Owner).Add(Owner,
                new MailContent("a", "a@example.test", "Plan", "First."), new MailContent("b", "b@example.test", "Re: Plan", "Second."))
            .Thread("plan", "a", "b");
        var agent = new FakeAIAgent("""{"summary":"Plan agreed.","recommendations":[]}""");

        var outcome = await Handler(agent, mail).RunAsync(Payload with { MessageId = "b", Thread = true }, Execution(), default);

        Assert.Equal((Owner, "personal", "b", MailAgentRunner.MaxMessages), Assert.Single(mail.ThreadReads));
        Assert.Equal("Summarized a thread of 2 messages.", outcome.Message);
    }

    [Fact]
    public async Task AnEmptyInboxIsSummarizedWithoutCopilot()
    {
        var agent = new FakeAIAgent();

        var outcome = await Handler(agent, new FakeMailContentSource(Owner)).RunAsync(Payload, Execution(), default);

        Assert.Equal("No messages to summarize.", outcome.Message);
        Assert.Null(Assert.Single(outcome.Result.Summaries).Description);
        Assert.Empty(agent.Runs);
    }

    private static SummarizeMessagesJobHandler Handler(FakeAIAgent agent, FakeMailContentSource mail) =>
        new(new MailAgentRunner(new FakeAgentFactory(agent), mail, new TayOs.Tests.Infrastructure.TestCurrentUser(Owner), Options.Create(new CopilotOptions()), TimeProvider.System));

    private static JobExecution Execution() =>
        new WorkerJobExecution(new JobSnapshot { Id = Guid.NewGuid(), OwnerId = Owner, ExecutionUser = TestUsers.Identity(Owner), Kind = MailJobKinds.SummarizeMessages, ConnectionAlias = "personal" }, leases: null!);
}
