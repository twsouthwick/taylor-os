using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Fakes;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class SummarizeMessagesJobHandlerTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly DashboardJobPayload Payload = new("mail", "Summarize Inbox", null);

    [Fact]
    public async Task HighlightsAreJoinedIntoTheSummaryDescription()
    {
        var mail = new FakeMailContentSource().Add(Owner, new MailContent("a", "a@example.test", "Invoice", "Pay by Friday."));
        var agent = new FakeAIAgent("""{"summary":"One invoice.","highlights":["Pay invoice","Reply to Sam"]}""");

        var outcome = await Handler(agent, mail).RunAsync(Payload, Execution(), default);

        var summary = Assert.Single(outcome.Result.Summaries);
        Assert.Equal(("Summarize Inbox", "One invoice.", "Pay invoice · Reply to Sam", "mail"),
            (summary.Title, summary.Value, summary.Description, summary.Source));
        Assert.Equal("Summarized 1 messages.", outcome.Message);
    }

    [Fact]
    public async Task AnEmptyInboxIsSummarizedWithoutCopilot()
    {
        var agent = new FakeAIAgent();

        var outcome = await Handler(agent, new FakeMailContentSource()).RunAsync(Payload, Execution(), default);

        Assert.Equal("No messages to summarize.", outcome.Message);
        Assert.Null(Assert.Single(outcome.Result.Summaries).Description);
        Assert.Empty(agent.Runs);
    }

    private static SummarizeMessagesJobHandler Handler(FakeAIAgent agent, FakeMailContentSource mail) =>
        new(new MailAgentRunner(new FakeAgentFactory(agent), mail, Options.Create(new CopilotOptions()), TimeProvider.System));

    private static JobExecution Execution() =>
        new(new JobSnapshot { Id = Guid.NewGuid(), OwnerId = Owner, Kind = JobKind.SummarizeMessages, ConnectionAlias = "personal" }, queue: null!);
}
