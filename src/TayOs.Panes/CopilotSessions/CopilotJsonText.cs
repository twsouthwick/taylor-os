using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TayOs.Components.Panes.CopilotSessions;

/// <summary>One part of a Copilot message: readable text, or a JSON object or array.</summary>
internal readonly record struct CopilotMessageSection(string? Text, JsonElement Json);

/// <summary>Finds JSON in untrusted Copilot session text. Nothing is interpreted beyond parsing.</summary>
internal static partial class CopilotJsonText
{
    public const int MaxDepth = 256;

    // A message can have many lines that start like JSON but aren't; stop trying after this many so a long message
    // can't make the parse quadratic.
    private const int MaxFailedCandidates = 32;

    /// <summary>Runs of invisible characters that senders use as padding.</summary>
    [GeneratedRegex(@"[\u034F\u200B\u00AD\uFEFF\u00A0\u2007\u202F]{4,}", RegexOptions.NonBacktracking)]
    public static partial Regex Padding { get; }

    /// <summary>The same padding still written as JSON escapes, as it appears in truncated JSON.</summary>
    [GeneratedRegex(@"(?:\\u(?:034f|200b|00ad|feff|00a0|2007|202f)){4,}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    public static partial Regex EscapedPadding { get; }

    public static bool IsTruncated(string text) => text.EndsWith("[TRUNCATED]", StringComparison.Ordinal);

    /// <summary>
    /// Splits a message into text and JSON sections. The whole message, a fenced <c>json</c> (or unlabeled) block,
    /// or an object or array that fills whole lines becomes a JSON section; anything else stays text.
    /// </summary>
    public static IReadOnlyList<CopilotMessageSection> Split(string text)
    {
        if (TryParseContainer(text, out var whole))
        {
            return [new(null, whole)];
        }

        var sections = new List<CopilotMessageSection>();
        var utf8 = new Utf8Cursor(text);
        var textStart = 0;
        var failed = 0;
        var position = 0;
        while (position < text.Length && failed < MaxFailedCandidates)
        {
            var lineEnd = LineEnd(text, position);
            var content = text.AsSpan(position, lineEnd - position);
            var indent = content.Length - content.TrimStart().Length;
            var trimmed = content.Trim();

            if (trimmed.StartsWith("```"))
            {
                var info = trimmed[3..].Trim();
                var bodyStart = NextLine(text, lineEnd);
                var close = FindClosingFence(text, bodyStart);
                if (close < 0)
                {
                    break;
                }

                var after = NextLine(text, LineEnd(text, close));
                if ((info.IsEmpty || info.Equals("json", StringComparison.OrdinalIgnoreCase))
                    && TryParseContainer(text[bodyStart..close], out var fenced))
                {
                    Add(sections, text, textStart, position);
                    sections.Add(new(null, fenced));
                    textStart = after;
                }
                else if (info.IsEmpty || info.Equals("json", StringComparison.OrdinalIgnoreCase))
                {
                    failed++;
                }

                position = after;
                continue;
            }

            if (trimmed.Length > 0 && trimmed[0] is '{' or '[')
            {
                var start = position + indent;
                if (utf8.TryReadValue(start, out var value, out var end)
                    && text.AsSpan(end, LineEnd(text, end) - end).IsWhiteSpace())
                {
                    Add(sections, text, textStart, position);
                    sections.Add(new(null, value));
                    textStart = NextLine(text, LineEnd(text, end));
                    position = textStart;
                    continue;
                }

                failed++;
            }

            position = NextLine(text, lineEnd);
        }

        if (sections.Count == 0)
        {
            return [new(text, default)];
        }

        Add(sections, text, textStart, text.Length);
        return sections;
    }

    /// <summary>Hides padding in text the way the JSON viewer hides it in values.</summary>
    public static string WithoutPadding(string text, bool truncated)
    {
        if (truncated && text.Split('\n').Any(line => line.AsSpan().TrimStart() is ['[' or '{' or '"', ..]))
        {
            text = EscapedPadding.Replace(text, "");
        }

        return Padding.Replace(text, "");
    }

    private static void Add(List<CopilotMessageSection> sections, string text, int start, int end)
    {
        var section = text[start..end].Trim('\r', '\n');
        if (!string.IsNullOrWhiteSpace(section))
        {
            sections.Add(new(section, default));
        }
    }

    private static bool TryParseContainer(string text, out JsonElement value)
    {
        value = default;
        var trimmed = text.AsSpan().Trim();
        if (trimmed.IsEmpty || trimmed[0] is not ('{' or '['))
        {
            return false;
        }

        try
        {
            value = JsonElement.Parse(text, new JsonDocumentOptions { MaxDepth = MaxDepth });
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // The message as UTF-8, encoded once. Candidates are read in increasing order, so the byte offset of each one
    // is counted on from the last.
    private sealed class Utf8Cursor(string text)
    {
        private byte[]? _bytes;
        private int _char;
        private int _byte;

        // Reads one JSON value that starts at start and reports where it ends, ignoring whatever follows it.
        public bool TryReadValue(int start, out JsonElement value, out int end)
        {
            _bytes ??= Encoding.UTF8.GetBytes(text);
            _byte += Encoding.UTF8.GetByteCount(text.AsSpan(_char, start - _char));
            _char = start;
            value = default;
            end = start;
            var reader = new Utf8JsonReader(_bytes.AsSpan(_byte), new JsonReaderOptions { MaxDepth = MaxDepth });
            try
            {
                value = JsonElement.ParseValue(ref reader);
            }
            catch (JsonException)
            {
                return false;
            }

            end = start + Encoding.UTF8.GetCharCount(_bytes.AsSpan(_byte, (int)reader.BytesConsumed));
            return true;
        }
    }

    private static int FindClosingFence(string text, int position)
    {
        while (position < text.Length)
        {
            var lineEnd = LineEnd(text, position);
            if (text.AsSpan(position, lineEnd - position).Trim() is "```")
            {
                return position;
            }

            position = NextLine(text, lineEnd);
        }

        return -1;
    }

    private static int LineEnd(string text, int position)
    {
        var index = text.IndexOf('\n', position);
        return index < 0 ? text.Length : index;
    }

    private static int NextLine(string text, int lineEnd) => Math.Min(lineEnd + 1, text.Length);
}
