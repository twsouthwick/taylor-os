using Microsoft.Extensions.Options;
using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Fakes;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class ClassifyMessagesJobHandlerTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly DashboardJobPayload Payload = new("mail", "Classify Inbox", null);
    private readonly IMailClassificationStore _store = Substitute.For<IMailClassificationStore>();

    [Fact]
    public async Task SavesTheVersionedContentIdsItReadForTheJobsOwnerAndMailbox()
    {
        // The Inbox store's IDs bind mailbox, content version and message; the handler must return them unchanged.
        var mail = new FakeMailContentSource(Owner).Add(Owner,
            new MailContent("personal:3:b", "a@vendor.example", "Contract to sign", "Please sign."),
            new MailContent("personal:0:c", "deals@shop.example", "Sale today only", "50% off."),
            new MailContent("personal:1:d", "it@corp.example", "Sign-in alert", "New sign-in."),
            new MailContent("personal:2:e", "friend@example.test", "Lunch?", "Free Friday?"));
        var agent = new FakeAIAgent("""
            {"classifications":[{"id":"m1","category":"take_action","reason":"Needs a signature."},
            {"id":"m2","category":"none","suggestion":"delete","reason":"Promotion."},
            {"id":"m3","category":"verify","reason":""},
            {"id":"m4","category":"reply","suggestion":"keep","reason":"Asks a question."}]}
            """);

        var outcome = await Handler(agent, mail).RunAsync(Payload, Execution(), default);

        await _store.Received(1).SaveAsync("personal", Arg.Is<IReadOnlyList<MailClassification>>(saved =>
            saved.Select(c => c.MessageId).SequenceEqual(new[] { "personal:3:b", "personal:0:c", "personal:1:d", "personal:2:e" })
            && saved[1].Suggestion == MailSuggestion.Delete), Arg.Any<CancellationToken>());
        Assert.Equal("Classified 4 messages: 1 reply, 1 take action, 1 verify, 1 no action.", outcome.Message);
        Assert.Equal([("Contract to sign", "Take action: Needs a signature.", 1), ("Sign-in alert", "Verify", 3),
            ("Lunch?", "Reply: Asks a question.", 2)],
            outcome.Result.Recommendations.Select(r => (r.Title, r.Description, r.Priority)));
    }

    [Fact]
    public async Task AnEmptyInboxSavesNothingAndReportsIt()
    {
        var outcome = await Handler(new FakeAIAgent(), new FakeMailContentSource(Owner)).RunAsync(Payload, Execution(), default);

        Assert.Equal("No messages to classify.", outcome.Message);
        await _store.Received(1).SaveAsync("personal", Arg.Is<IReadOnlyList<MailClassification>>(c => c.Count == 0),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AFailedRunSavesNothing()
    {
        var mail = new FakeMailContentSource(Owner).Add(Owner, new MailContent("personal:0:a", "a@example.test", "Subject", "Body"));

        await Assert.ThrowsAsync<JobFailedException>(() =>
            Handler(new FakeAIAgent(new InvalidOperationException("Synthetic")), mail).RunAsync(Payload, Execution(), default));

        await _store.DidNotReceiveWithAnyArgs().SaveAsync(default, default!, default);
    }

    private ClassifyMessagesJobHandler Handler(FakeAIAgent agent, FakeMailContentSource mail) =>
        new(new MailAgentRunner(new FakeAgentFactory(agent), mail, new TayOs.Tests.Infrastructure.TestCurrentUser(Owner), Options.Create(new CopilotOptions()), TimeProvider.System), _store);

    private static JobExecution Execution() =>
        new WorkerJobExecution(new JobSnapshot { Id = Guid.NewGuid(), OwnerId = Owner, ExecutionUser = TestUsers.Identity(Owner), Kind = MailJobKinds.ClassifyMessages, ConnectionAlias = "personal" }, leases: null!);
}
