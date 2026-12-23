using System.Text.Json;
using Microsoft.Extensions.AI;
using TayOs.Mail;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class InboxTriageInferenceTests
{
    [Fact]
    public void FingerprintRemainsCompatibleWithSavedTriage()
    {
        using var chat = new TriageChat();
        var inference = CreateInference(chat);
        ConversationMessage[] messages =
        [
            new("first", new(2026, 12, 18, 9, 0, 0, TimeSpan.FromHours(-8)), "A & B", "R\u00e9sum\u00e9", "Review \"today\".\n"),
            new("second", new(2026, 12, 18, 18, 0, 0, TimeSpan.Zero), "C", "Re: R\u00e9sum\u00e9", "Done \U0001F44D")
        ];
        TriageTarget[] targets = [new("second", 2, "previous") { FolderId = "inbox", FolderName = "Inbox" }, new("first", 1, null)];

        var fingerprint = inference.GetType().GetMethod("Fingerprint")!
            .CreateDelegate<Func<IReadOnlyList<ConversationMessage>, TriageTarget[], string>>(inference);

        Assert.Equal("012B50AA591FB2CC2BBD373CF6FD4326B8FC3057F15F1FF3E0D10AA100C4E81D", fingerprint(messages, targets));
    }

    [Theory]
    [InlineData(5000, 0)]
    [InlineData(5001, 1)]
    public async Task EvidenceUsesTheSerializedCharacterThreshold(int length, int extracts)
    {
        var sent = new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
        const string tail = "\u00e9\U0001F44D\n\"";
        var overhead = JsonSerializer.Serialize(new[] { new { Ref = "m1", Sent = sent, From = "A", Subject = "S", Text = tail } }).Length;
        var body = new string('a', length - overhead) + tail;

        await AssertEvidenceCalls(new("first", sent, "A", "S", body), extracts, reductions: 0);
    }

    [Fact]
    public async Task EvidenceStillReducesMoreThanSixChunks()
    {
        await AssertEvidenceCalls(
            new("first", new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero), "A", "S", new string('a', 30_000) + "Last part"),
            extracts: 7, reductions: 2);
    }

    [Fact]
    public void ConversationHtmlKeepsVisibleTextAndDiscardsEmbeddedCode()
    {
        var text = MailHtml.Converter.Convert(
            "<p>Inbox reply</p><img src='https://example.test/tracker'><script>Hidden text</script>");

        Assert.Equal("Inbox reply", text.Trim());
    }

    private static object CreateInference(IChatClient chat) =>
        Activator.CreateInstance(typeof(MailModule).Assembly.GetType("TayOs.Mail.InboxTriageInference", throwOnError: true)!, chat)!;

    private static async Task AssertEvidenceCalls(ConversationMessage message, int extracts, int reductions)
    {
        using var chat = new TriageChat();
        var inference = CreateInference(chat);
        var run = inference.GetType().GetMethod("SummarizeAsync")!.Invoke(inference,
            [Guid.Empty, Guid.Empty, "fixture", new[] { message }, new TriageTarget[] { new(message.Id, 1, null) },
                (Func<CancellationToken, Task>)(_ => Task.CompletedTask), CancellationToken.None]);

        await Assert.IsAssignableFrom<Task>(run);

        Assert.Equal(Enumerable.Repeat("extract", extracts).Concat(Enumerable.Repeat("reduce", reductions)).Append("triage"), chat.Calls);
    }

    private sealed class TriageChat : IChatClient
    {
        public List<string> Calls { get; } = [];

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("fake", defaultModelId: "fixture-model") : null;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var prompt = Assert.Single(messages).Text!;
            using var json = JsonDocument.Parse(prompt[(prompt.IndexOf('\n') + 1)..]);
            string reply;
            if (json.RootElement.TryGetProperty("parts", out var parts))
            {
                Calls.Add(parts[0].TryGetProperty("part", out _) ? "extract" : "reduce");
                reply = JsonSerializer.Serialize(new { covered = parts.EnumerateArray().Select(part => part.GetProperty("id").GetString()), notes = "Evidence." });
            }
            else
            {
                Calls.Add("triage");
                reply = """{"summary":"Summary.","messages":[{"id":"m1","category":"fyi","why":"","actions":[]}]}""";
            }
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void Dispose() { }
    }
}
