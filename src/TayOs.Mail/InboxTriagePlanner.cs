using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;

namespace TayOs.Mail;

/// <summary>
/// Plans automatic triage of one conversation without calling Copilot: the fingerprint that decides whether a thread
/// needs inference, how its evidence is chunked and reduced, and how each reply is validated before anything is saved.
/// </summary>
internal static class InboxTriagePlanner
{
    public const int FanIn = 6;
    public const int TargetsPerRequest = 8;
    private const int ChunkSize = 5_000;
    private const int EvidenceLimit = 800;
    private const string PromptVersion = "synced-mail-triage.v2";

    public static string Fingerprint(string? model, IReadOnlyList<ConversationMessage> messages, TriageTarget[] targets)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var buffer = new HashBuffer(hash);
        using var writer = new Utf8JsonWriter(buffer);
        Append(new { PromptVersion, Model = model });
        foreach (var message in messages) Append(message);
        foreach (var target in targets) Append(new { target.Id, target.Version, target.FolderId, target.FolderName });
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        hash.GetHashAndReset(digest);
        return Convert.ToHexString(digest);

        void Append<T>(T value)
        {
            JsonSerializer.Serialize(writer, value);
            writer.Reset();
        }
    }

    /// <summary>Numbers the messages for the prompt, so provider identifiers never reach Copilot, and splits each body into parts.</summary>
    public static Conversation Index(IReadOnlyList<ConversationMessage> messages)
    {
        var indexed = messages.Select((m, i) => (Message: m, Ref: $"m{i + 1}")).ToArray();
        var references = indexed.ToDictionary(m => m.Message.Id, m => m.Ref, StringComparer.Ordinal);
        var parts = indexed.SelectMany(m => Chunks(m.Message.Body).Select(text =>
            new Chunk(m.Ref, m.Message.Sent, m.Message.From, m.Message.Subject, text))).ToArray();
        return new(references, parts, FitsInOnePrompt(parts));
    }

    public static string ValidateEvidence(EvidenceReply reply, IEnumerable<string> expected) =>
        reply.Covered is { } covered && InputReferences.CoverExactly(covered, expected)
            ? Required(reply.Notes, EvidenceLimit) : throw AiReplies.InvalidOutput();

    /// <summary>The thread summary from a triage reply, once it names each requested reference exactly once.</summary>
    public static string ValidateTriage(TriageReply reply, IEnumerable<string> requested) =>
        reply.Messages is { } items && InputReferences.CoverExactly(items.Select(i => i?.Id), requested)
            ? Required(reply.Summary, 300) : throw AiReplies.InvalidOutput();

    public static SavedTriage Accept(MessageReply item, TriageTarget target, Guid grant, string fingerprint, string summary)
    {
        var category = item.Category switch
        {
            "needs_you" => BriefingSection.NeedsYou,
            "fyi" => BriefingSection.Fyi,
            "junk" => BriefingSection.Junk,
            _ => throw AiReplies.InvalidOutput()
        };
        if (item.Actions is not { Count: <= 5 } actions || category != BriefingSection.NeedsYou && (item.Why != "" || actions.Count != 0))
            throw AiReplies.InvalidOutput();
        return new(grant, target.Version, fingerprint, category, summary,
            category == BriefingSection.NeedsYou ? Required(item.Why, 200) : "",
            actions.Select(a => Required(a, 150)).Distinct(StringComparer.Ordinal).ToArray())
            { FolderId = target.FolderId, FolderName = target.FolderName };
    }

    private static bool FitsInOnePrompt(Chunk[] parts)
    {
        // The default JSON encoder escapes non-ASCII, so UTF-8 bytes equal UTF-16 code units here.
        using var writer = new Utf8JsonWriter(Stream.Null);
        writer.WriteStartArray();
        foreach (var part in parts)
        {
            JsonSerializer.Serialize(writer, part);
            if (writer.BytesCommitted >= ChunkSize) return false; // The closing bracket still remains.
        }
        writer.WriteEndArray();
        writer.Flush();
        return writer.BytesCommitted <= ChunkSize;
    }

    private static string Required(string? value, int max) =>
        value is { Length: > 0 } && AiReplies.Clean(value, max + 1) is { Length: > 0 } clean && clean.Length <= max
            ? clean : throw AiReplies.InvalidOutput();

    private static IEnumerable<string> Chunks(string body)
    {
        if (body.Length == 0) yield return "";
        for (var start = 0; start < body.Length;)
        {
            var length = Math.Min(ChunkSize, body.Length - start);
            if (start + length < body.Length && char.IsHighSurrogate(body[start + length - 1])) length--;
            yield return body.Substring(start, length);
            start += length;
        }
    }

    /// <param name="FitsInOnePrompt">True when the parts can be sent as evidence directly, without extracting notes.</param>
    internal sealed record Conversation(IReadOnlyDictionary<string, string> References, Chunk[] Parts, bool FitsInOnePrompt);
    internal sealed record Chunk(string Ref, DateTimeOffset Sent, string From, string Subject, string Text);
    internal sealed record EvidenceReply(string?[]? Covered, string? Notes);
    internal sealed record TriageReply(string? Summary, List<MessageReply?>? Messages);
    internal sealed record MessageReply(string? Id, string? Category, string? Why, List<string?>? Actions);

    private sealed class HashBuffer(IncrementalHash hash) : IBufferWriter<byte>, IDisposable
    {
        private byte[]? buffer;

        public void Advance(int count) => hash.AppendData(buffer.AsSpan(0, count));
        public Memory<byte> GetMemory(int sizeHint = 0) => GetBuffer(sizeHint);
        public Span<byte> GetSpan(int sizeHint = 0) => GetBuffer(sizeHint);

        private byte[] GetBuffer(int sizeHint)
        {
            if (buffer is null || buffer.Length < sizeHint)
            {
                var next = ArrayPool<byte>.Shared.Rent(Math.Max(1, sizeHint));
                Dispose();
                buffer = next;
            }
            return buffer;
        }

        public void Dispose()
        {
            if (buffer is null) return;
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            buffer = null;
        }
    }
}
