using System.Text.Json;
using Microsoft.Extensions.AI;
using NSubstitute;
using TayOs.Models;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;
using static TayOs.Mail.Tests.MailTestHost;

namespace TayOs.Mail.Tests;

[Trait("Category", "Unit")]
public sealed class InboxTriageTests
{
    private const string NeedsReply = """
        {"summary":"Review the report.","messages":[{"id":"m1","category":"needs_you","why":"The sender asked for review.","actions":["Review report"]}]}
        """;
    private const string FyiReply = """{"summary":"Summary.","messages":[{"id":"m1","category":"fyi","why":"","actions":[]}]}""";

    [Fact]
    public async Task AnUnchangedConversationKeepsItsSavedTriageWithoutCallingCopilot()
    {
        // Arrange
        ConversationMessage[] messages =
        [
            new("first", new(2026, 12, 18, 9, 0, 0, TimeSpan.FromHours(-8)), "A & B", "R\u00e9sum\u00e9", "Review \"today\".\n"),
            new("second", new(2026, 12, 18, 18, 0, 0, TimeSpan.Zero), "C", "Re: R\u00e9sum\u00e9", "Done \U0001F44D")
        ];
        // Saved triage carries this fingerprint, so changing how it's computed would re-triage every saved conversation.
        const string saved = "012B50AA591FB2CC2BBD373CF6FD4326B8FC3057F15F1FF3E0D10AA100C4E81D";
        var chat = new ScriptedChatClient();
        await using var test = await CreateAsync(chat: chat, conversations: Conversation(_ => messages));
        test.Triage.Add(new("t:thread", "thread",
            [new("second", 2, saved) { FolderId = "inbox", FolderName = "Inbox" }, new("first", 1, saved)]));

        // Act
        var outcome = await test.TriageAsync();

        // Assert
        Assert.Empty(chat.Runs);
        Assert.Empty(test.Triage.Saved);
        Assert.Empty(test.Triage.Errors);
        Assert.True(test.Triage.Completed);
        Assert.Contains("sweep finished", outcome.Message);
    }

    [Theory]
    [InlineData(5000, new[] { "triage" })]
    [InlineData(5001, new[] { "extract", "triage" })]
    public async Task EvidenceIsExtractedOnlyWhenTheSerializedConversationExceedsOnePrompt(int length, string[] expected)
    {
        // Arrange
        var sent = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
        const string tail = "\u00e9\U0001F44D\n\"";
        var overhead = JsonSerializer.Serialize(new[] { new { Ref = "m1", Sent = sent, From = "A", Subject = "S", Text = tail } }).Length;
        var body = new string('a', length - overhead) + tail;
        var chat = new ScriptedChatClient([.. expected.Select(Reply)]);
        await using var test = await CreateAsync(chat: chat,
            conversations: Conversation(_ => [new("first", sent, "A", "S", body)]));
        test.Triage.Add(Thread("first"));

        // Act
        await test.TriageAsync();

        // Assert
        Assert.Equal(expected, Calls(chat));
        Assert.Equal(BriefingSection.Fyi, test.Triage.Saved["first"].Section);
    }

    [Fact]
    public async Task MoreThanSixEvidenceNotesAreReducedInGroupsBeforeTriage()
    {
        // Arrange
        string[] expected = [.. Enumerable.Repeat("extract", 7), "reduce", "reduce", "triage"];
        var chat = new ScriptedChatClient([.. expected.Select((call, i) => call == "reduce" ? Reduce(i == 7 ? 6 : 1) : Reply(call))]);
        await using var test = await CreateAsync(chat: chat, conversations: Conversation(_ =>
            [new("first", new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero), "A", "S", new string('a', 30_000) + "Last part")]));
        test.Triage.Add(Thread("first"));

        // Act
        await test.TriageAsync();

        // Assert
        Assert.Equal(expected, Calls(chat));
        Assert.Contains("Last part", Prompt(chat.Runs[6].Messages));
    }

    [Fact]
    public async Task LateActionsInALongThreadReachTheRightInboxMessageWithoutSendingProviderIds()
    {
        // Arrange
        const string tail = "Sign the revised lease on Friday";
        var sent = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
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
        var chat = new ScriptedChatClient([.. replies]);
        await using var test = await CreateAsync(chat: chat, conversations: Conversation(_ =>
        [
            new("sent-provider-id", sent, "Owner", "Lease", "We started the lease review."),
            new("reply-provider-id", sent.AddHours(1), "Lawyer", "Lease", new string('a', 35_000) + tail),
            new("inbox-provider-id", sent.AddHours(2), "Building manager", "Lease", "For your information: the office is open.")
        ]));
        test.Triage.Add(new("t:lease", "lease", [new("inbox-provider-id", 1, null), new("reply-provider-id", 1, null)]));

        // Act
        await test.TriageAsync();

        // Assert
        var reply = test.Triage.Saved["reply-provider-id"];
        Assert.Equal((BriefingSection.NeedsYou, tail), (reply.Section, Assert.Single(reply.Actions)));
        var info = test.Triage.Saved["inbox-provider-id"];
        Assert.Equal(BriefingSection.Fyi, info.Section);
        Assert.Empty(info.Actions);
        var prompts = chat.Runs.Select(run => Prompt(run.Messages)).ToArray();
        Assert.Contains("We started the lease review.", prompts[0]);
        Assert.Contains(tail, prompts[8]);
        Assert.Contains("the office is open", prompts[9]);
        Assert.Contains(tail, prompts[^2]);
        Assert.Contains(tail, prompts[^1]);
        Assert.All(prompts, prompt => Assert.DoesNotContain("-provider-id", prompt));
    }

    [Fact]
    public async Task AWatchedFolderMessageIsTriagedWithItsFolderName()
    {
        // Arrange
        var chat = new ScriptedChatClient(NeedsReply);
        await using var test = await CreateAsync(chat: chat, conversations: Conversation(_ => [Message("a", "Review report")]));
        test.Triage.Add(new("m:a", null, [new("a", 1, null) { FolderId = "receipts", FolderName = "Receipts" }]));

        // Act
        await test.TriageAsync();

        // Assert
        using var data = JsonDocument.Parse(Json(Assert.Single(chat.Runs).Messages));
        Assert.Equal("Receipts", data.RootElement.GetProperty("folders").GetProperty("m1").GetString());
        var saved = test.Triage.Saved["a"];
        Assert.Equal((BriefingSection.NeedsYou, "Receipts", test.Revision), (saved.Section, saved.FolderName, saved.Grant));
    }

    [Fact]
    public async Task AReplyAboutAMessageThatWasNotSentKeepsTheConversationUnchangedAndRecordsWhy()
    {
        // Arrange
        var chat = new ScriptedChatClient("""{"summary":"Summary","messages":[{"id":"m2","category":"fyi","why":"","actions":[]}]}""");
        await using var test = await CreateAsync(chat: chat, conversations: Conversation(_ => [Message("real", "Contents")]));
        test.Triage.Add(Thread("real"));

        // Act
        await test.TriageAsync();

        // Assert
        Assert.Single(chat.Runs);
        Assert.Empty(test.Triage.Saved);
        Assert.Contains("didn't pass validation", test.Triage.Errors["m:real"]);
        Assert.True(test.Triage.Completed);
    }

    [Theory]
    [InlineData("read", 0)]
    [InlineData("startup", 0)]
    [InlineData("reply", 1)]
    public async Task ConsentRevokedDuringARunStopsItBeforeDispatchOrPublication(string revokedDuring, int dispatched)
    {
        // Arrange
        MailTestHost? host = null;
        var scripted = new ScriptedChatClient(NeedsReply);
        var chat = new Revoking(scripted,
            before: () => host!.Triage.Revoked |= revokedDuring == "startup",
            after: () => host!.Triage.Revoked |= revokedDuring == "reply");
        await using var test = host = await CreateAsync(chat: chat, conversations: Conversation(_ =>
        {
            host!.Triage.Revoked |= revokedDuring == "read";
            return [Message("a", "Review report")];
        }));
        test.Triage.Add(Thread("a"));

        // Act
        var failure = await Record.ExceptionAsync(() => test.TriageAsync());

        // Assert
        Assert.Equal(InboxTriageSupersededException.ErrorCode, Assert.IsType<JobFailedException>(failure).ErrorCode);
        Assert.Equal(dispatched, scripted.Runs.Count);
        Assert.Empty(test.Triage.Saved);
    }

    [Fact]
    public async Task ASweepConsentedUnderAnEarlierGrantReadsNothingAfterTheMailboxIsReconnected()
    {
        // Arrange
        var chat = new ScriptedChatClient();
        var conversations = Substitute.For<IConversationFeature>();
        await using var test = await CreateAsync(chat: chat, conversations: conversations);
        test.Triage.Grant = Guid.NewGuid();
        test.Triage.Add(Thread("a"));

        // Act
        var failure = await Record.ExceptionAsync(() => test.TriageAsync());

        // Assert
        Assert.Equal(InboxTriageSupersededException.ErrorCode, Assert.IsType<JobFailedException>(failure).ErrorCode);
        Assert.Empty(chat.Runs);
        await conversations.DidNotReceiveWithAnyArgs().ReadAsync(null!, null!, default);
    }

    [Fact]
    public async Task TheSchedulerQueuesTriageForEachDueMailbox()
    {
        // Arrange
        await using var test = await CreateAsync();
        test.DueTriage.Add(test.OwnerId, Alias);
        var scheduler = Assert.Single(test.HostedServices);

        // Act
        await scheduler.StartAsync(default);
        var queued = await test.FirstQueued.WaitAsync(TimeSpan.FromSeconds(30));
        await scheduler.StopAsync(default);

        // Assert
        Assert.Equal((MailJobKinds.TriageInbox, Alias), (queued.Kind, queued.ConnectionAlias));
    }

    private static TriageThread Thread(string id) => new("m:" + id, null, [new(id, 1, null)]);

    private static ConversationMessage Message(string id, string body) => new(id, DateTimeOffset.UnixEpoch, "", "Report", body);

    private static IConversationFeature Conversation(Func<TriageThread, IReadOnlyList<ConversationMessage>> read)
    {
        var feature = Substitute.For<IConversationFeature>();
        feature.ReadAsync(Arg.Any<TriageThread>(), Arg.Any<ProviderRequestCheck>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await call.Arg<ProviderRequestCheck>()(call.Arg<CancellationToken>());
            return read(call.Arg<TriageThread>());
        });
        return feature;
    }

    private static string Reply(string call) => call switch
    {
        "extract" => """{"covered":["p1"],"notes":"Evidence."}""",
        "triage" => FyiReply,
        _ => throw new ArgumentOutOfRangeException(nameof(call))
    };

    private static string Reduce(int parts) => JsonSerializer.Serialize(new
    {
        covered = Enumerable.Range(1, parts).Select(i => $"p{i}"),
        notes = "Evidence."
    });

    private static string Prompt(IReadOnlyList<ChatMessage> messages) => Assert.Single(messages).Text;

    private static string Json(IReadOnlyList<ChatMessage> messages)
    {
        var prompt = Prompt(messages);
        return prompt[(prompt.IndexOf('\n') + 1)..];
    }

    private static string[] Calls(ScriptedChatClient chat) => [.. chat.Runs.Select(run =>
    {
        using var json = JsonDocument.Parse(Json(run.Messages));
        return json.RootElement.TryGetProperty("parts", out var parts)
            ? parts[0].TryGetProperty("part", out _) ? "extract" : "reduce"
            : "triage";
    })];

    // Changes state as the chat client starts, after the module's own check, and again once Copilot has replied.
    private sealed class Revoking(IChatClient inner, Action before, Action after) : DelegatingChatClient(inner)
    {
        public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            before();
            var response = await base.GetResponseAsync(messages, options, cancellationToken);
            after();
            return response;
        }
    }
}
