using System.Buffers;
using System.Globalization;
using System.Text;

namespace TayOs.Services;

internal static class InboxText
{
    public static string Clean(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        // Work by code point so a supplementary format character (such as a tag character) is filtered and a
        // surrogate pair is never split: PostgreSQL rejects text that isn't valid UTF-8.
        var builder = new StringBuilder(Math.Min(value.Length, maxLength));
        Span<char> encoded = stackalloc char[2];
        for (var index = 0; index < value.Length;)
        {
            if (Rune.DecodeFromUtf16(value.AsSpan(index), out var rune, out var consumed) != OperationStatus.Done)
            {
                rune = Rune.ReplacementChar;
            }
            index += Math.Max(consumed, 1);
            if (Rune.IsControl(rune) || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format)
            {
                rune = new Rune(' ');
            }
            if (builder.Length + rune.Utf16SequenceLength > maxLength)
            {
                break;
            }
            builder.Append(encoded[..rune.EncodeToUtf16(encoded)]);
        }
        return builder.ToString().Trim();
    }
}
