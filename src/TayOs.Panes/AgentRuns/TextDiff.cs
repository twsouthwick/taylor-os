using System.Text.RegularExpressions;

namespace TayOs.Components.Panes.AgentRuns;

internal enum TextDiffKind
{
    Same,
    Removed,
    Added
}

internal sealed record TextDiffPart(TextDiffKind Kind, string Text);

/// <summary>A word-level diff of two texts, for showing a proposed change next to the text it replaces.</summary>
internal static partial class TextDiff
{
    // Bounds the comparison table; larger changed regions are shown as one removal and one addition.
    private const int MaxCells = 250_000;

    public static IReadOnlyList<TextDiffPart> Compute(string before, string after)
    {
        var a = Tokens(before);
        var b = Tokens(after);
        var prefix = 0;
        while (prefix < a.Length && prefix < b.Length && a[prefix] == b[prefix]) prefix++;
        var suffix = 0;
        while (suffix < a.Length - prefix && suffix < b.Length - prefix && a[^(suffix + 1)] == b[^(suffix + 1)]) suffix++;

        var parts = new List<TextDiffPart>();
        Add(parts, TextDiffKind.Same, a[..prefix]);
        var removed = a[prefix..(a.Length - suffix)];
        var added = b[prefix..(b.Length - suffix)];
        if ((long)removed.Length * added.Length > MaxCells)
        {
            Add(parts, TextDiffKind.Removed, removed);
            Add(parts, TextDiffKind.Added, added);
        }
        else
        {
            Middle(parts, removed, added);
        }
        Add(parts, TextDiffKind.Same, a[(a.Length - suffix)..]);
        return Cluster(parts);
    }

    // Changes separated only by whitespace read as one removed phrase followed by one added phrase.
    private static List<TextDiffPart> Cluster(List<TextDiffPart> parts)
    {
        var result = new List<TextDiffPart>();
        var index = 0;
        while (index < parts.Count)
        {
            if (parts[index].Kind == TextDiffKind.Same)
            {
                result.Add(parts[index++]);
                continue;
            }
            var end = index;
            for (var next = index; next < parts.Count; next++)
            {
                if (parts[next].Kind != TextDiffKind.Same)
                {
                    end = next;
                }
                else if (!string.IsNullOrWhiteSpace(parts[next].Text))
                {
                    break;
                }
            }
            var cluster = parts[index..(end + 1)];
            var removed = string.Concat(cluster.Where(part => part.Kind != TextDiffKind.Added).Select(part => part.Text));
            var added = string.Concat(cluster.Where(part => part.Kind != TextDiffKind.Removed).Select(part => part.Text));
            if (removed.Length > 0) result.Add(new(TextDiffKind.Removed, removed));
            if (added.Length > 0) result.Add(new(TextDiffKind.Added, added));
            index = end + 1;
        }
        return result;
    }

    private static void Middle(List<TextDiffPart> parts, string[] a, string[] b)
    {
        var lengths = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
        {
            for (var j = b.Length - 1; j >= 0; j--)
            {
                lengths[i, j] = a[i] == b[j] ? lengths[i + 1, j + 1] + 1 : Math.Max(lengths[i + 1, j], lengths[i, j + 1]);
            }
        }
        int x = 0, y = 0;
        while (x < a.Length || y < b.Length)
        {
            if (x < a.Length && y < b.Length && a[x] == b[y])
            {
                Add(parts, TextDiffKind.Same, [a[x++]]);
                y++;
            }
            else if (x < a.Length && (y == b.Length || lengths[x + 1, y] >= lengths[x, y + 1]))
            {
                Add(parts, TextDiffKind.Removed, [a[x++]]);
            }
            else
            {
                Add(parts, TextDiffKind.Added, [b[y++]]);
            }
        }
    }

    // Adjacent tokens of one kind merge into a single part.
    private static void Add(List<TextDiffPart> parts, TextDiffKind kind, string[] tokens)
    {
        if (tokens.Length == 0) return;
        var text = string.Concat(tokens);
        if (parts.Count > 0 && parts[^1].Kind == kind)
        {
            parts[^1] = parts[^1] with { Text = parts[^1].Text + text };
        }
        else
        {
            parts.Add(new(kind, text));
        }
    }

    private static string[] Tokens(string text) => [.. Token().Matches(text).Select(match => match.Value)];

    [GeneratedRegex(@"\s+|[^\s]+")]
    private static partial Regex Token();
}
