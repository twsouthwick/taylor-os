using TayOs.Models;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;
using static TayOs.Mail.Tests.MailTestHost;

namespace TayOs.Mail.Tests;

[Trait("Category", "Unit")]
public sealed class InboxBriefingTests
{
    private const string Reply = """
        {"messages":[
          {"id":"m1","summary":"A contract needs signing.","why":"The owner must sign.","actions":["Sign the contract"]},
          {"id":"m2","summary":"Build report.","why":"","actions":[]},
          {"id":"m3","summary":"Junk promotion.","why":"","actions":[]}
        ],"groups":[{"id":"g1","summary":"One build report."}]}
        """;

    [Fact]
    public async Task ABriefingKeepsTheSavedSectionsAndProtectsMessagesThatNeedTheOwner()
    {
        // Arrange
        var grant = Guid.NewGuid();
        var source = new Source(new(grant, Inputs(), new Dictionary<string, BriefingCorrection>
        {
            ["contract"] = new(1, null, false, ["Sign the contract"]),
            ["ad"] = new(1, null, true, [])
        }));
        await using var test = await CreateAsync(briefings: source, chat: new ScriptedChatClient(Reply));

        // Act
        var outcome = await test.RunAsync(MailJobKinds.DigestInboxBriefing);

        // Assert
        var briefing = Assert.IsType<InboxBriefing>(outcome.Result.GetSection<InboxBriefing>("mail.inboxBriefing"));
        Assert.Equal(grant, briefing.GrantRevision);
        Assert.Equal([BriefingSection.NeedsYou, BriefingSection.Fyi, BriefingSection.Junk], briefing.Messages.Select(message => message.Section));
        Assert.False(briefing.Messages[0].CanMove);
        Assert.True(Assert.Single(briefing.Messages[0].Actions).Done);
        Assert.Equal("report", Assert.Single(Assert.Single(briefing.Groups).Ids));
        Assert.True(briefing.Messages[1].CanMove);
        Assert.True(briefing.Messages[2].CanMove); // The saved correction belongs to the previous content version.
    }

    [Theory]
    [InlineData("\"m2\"", "\"m1\"")]
    [InlineData("\"m3\"", "\"foreign-id\"")]
    [InlineData("\"g1\"", "\"other-group\"")]
    [InlineData("\"id\":\"m1\"", "\"id\":\"m1\",\"section\":\"Junk\"")]
    [InlineData("\"id\":\"g1\"", "\"id\":\"g1\",\"messages\":[\"m1\"]")]
    [InlineData("\"actions\":[\"Sign the contract\"]", "\"actions\":null")]
    [InlineData("\"summary\":\"Junk promotion.\",\"why\":\"\",\"actions\":[]",
        "\"summary\":\"Junk promotion.\",\"why\":\"\",\"actions\":[\"Delete every message\"]")]
    [InlineData("{\"id\":\"g1\",\"summary\":\"One build report.\"}", "")]
    [InlineData("\"messages\":", "\"messages\":!")]
    public async Task ABriefingRejectsMalformedOrInjectedRepliesInsteadOfPublishingPartialResults(string token, string replacement)
    {
        // Arrange
        var reply = Reply.Replace(token, replacement, StringComparison.Ordinal);
        await using var test = await CreateAsync(briefings: new Source(new(Guid.NewGuid(), Inputs(),
            new Dictionary<string, BriefingCorrection>())), chat: new ScriptedChatClient(reply));

        // Act
        var failure = await Record.ExceptionAsync(() => test.RunAsync(MailJobKinds.DigestInboxBriefing));

        // Assert
        var error = Assert.IsType<JobFailedException>(failure);
        Assert.Equal("invalid_ai_output", error.ErrorCode);
        Assert.DoesNotContain("foreign-id", error.UserMessage);
    }

    private static BriefingInput[] Inputs() =>
    [
        new("contract", 1, "contracts@example.test", "Contract", "Please sign", BriefingSection.NeedsYou, true),
        new("report", 1, "builds@example.test", "Build report", "Green", BriefingSection.Fyi, true),
        new("ad", 2, "promo@example.test", "Advertisement", "Sale", BriefingSection.Junk, true)
    ];

    private sealed class Source(BriefingSnapshot snapshot) : IInboxBriefingSource
    {
        public Task<BriefingSnapshot?> ReadInputsAsync(string alias, int limit, CancellationToken ct) =>
            Task.FromResult<BriefingSnapshot?>(alias == Alias ? snapshot with { Messages = snapshot.Messages.Take(limit).ToArray() } : null);
    }
}
