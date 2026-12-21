using System.Text.RegularExpressions;

namespace TayOs.Components.Panes.Layout.Cards;

public partial class CardInlineText
{
    [GeneratedRegex(@"\*\*(?<strong>[^*\r\n]+)\*\*|\*(?<emphasis>[^*\r\n]+)\*|`(?<code>[^`\r\n]+)`",
        RegexOptions.NonBacktracking)]
    private static partial Regex InlineFormatting();
}
