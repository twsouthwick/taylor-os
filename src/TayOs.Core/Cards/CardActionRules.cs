using System.Text.RegularExpressions;

namespace TayOs.Cards;

/// <summary>Validation shared by the parser and the builder for card actions.</summary>
public static partial class CardActionRules
{
    public const int MaxActionsPerSet = 6;
    public const int MaxUrlLength = 2048;
    public const int MaxVerbLength = 64;
    public const int MaxDataEntries = 16;
    public const int MaxDataKeyLength = 64;
    public const int MaxDataValueLength = 256;

    /// <summary>Lowercase dot- or dash-separated segments, such as <c>mail.archive</c>.</summary>
    public static bool IsValidVerb(string? verb) => verb is { Length: > 0 and <= MaxVerbLength } && Verb().IsMatch(verb);

    /// <summary>Absolute <c>https</c> URLs with a host and without credentials.</summary>
    public static bool IsAllowedUrl(Uri? url) => url is { IsAbsoluteUri: true }
        && url.Scheme == Uri.UriSchemeHttps
        && url.Host.Length > 0
        && url.UserInfo.Length == 0
        && url.OriginalString.Length <= MaxUrlLength;

    public static bool IsValidDataKey(string? key) => key is { Length: > 0 and <= MaxDataKeyLength } && DataKey().IsMatch(key);

    public static bool IsValidDataValue(string? value) => value is { Length: <= MaxDataValueLength } && !value.Any(char.IsControl);

    internal static T Validate<T>(T action) where T : CardAction
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(action.Title);
        if (string.IsNullOrWhiteSpace(action.Title) || CardParser.ContainsHtml(action.Title))
            throw new ArgumentException("Card action titles must be plain, non-empty text.", nameof(action));
        if (!Enum.IsDefined(action.Style))
            throw new ArgumentOutOfRangeException(nameof(action));

        switch (action)
        {
            case OpenUrlAction open when !IsAllowedUrl(open.Url):
                throw new ArgumentException("Card links must be absolute https URLs without credentials.", nameof(action));
            case SubmitAction submit:
                if (!IsValidVerb(submit.Verb))
                    throw new ArgumentException("Card action verbs must be lowercase dot- or dash-separated names.", nameof(action));
                ArgumentNullException.ThrowIfNull(submit.Data);
                if (submit.Data.Count > MaxDataEntries
                    || submit.Data.Any(entry => !IsValidDataKey(entry.Key) || !IsValidDataValue(entry.Value)))
                    throw new ArgumentException("Card action data exceeds the supported keys, values or size.", nameof(action));
                break;
            case OpenUrlAction:
                break;
            default:
                throw new ArgumentException($"Unsupported card action {action.GetType().Name}.", nameof(action));
        }

        return action;
    }

    [GeneratedRegex(@"^[a-z][a-z0-9]*(?:[.-][a-z0-9]+)*\z", RegexOptions.NonBacktracking)]
    private static partial Regex Verb();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_.-]*\z", RegexOptions.NonBacktracking)]
    private static partial Regex DataKey();
}
