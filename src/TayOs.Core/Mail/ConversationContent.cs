using TayOs.Accounts;

namespace TayOs.Mail;

public static class ConversationContent
{
    public const int MaxConversationChars = 512_000;

    public static IReadOnlyList<ConversationMessage> Complete(TriageThread thread, List<ConversationMessage> messages)
    {
        var ids = messages.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        if (ids.Count != messages.Count || !thread.Targets.All(t => ids.Contains(t.Id))) throw Incomplete();
        return messages.OrderBy(m => m.Sent).ThenBy(m => m.Id, StringComparer.Ordinal).ToArray();
    }

    public static string CheckedText(string text) => text.Length <= MaxConversationChars ? text : throw Incomplete();

    public static void Add(List<ConversationMessage> messages, ConversationMessage message, ref int budget)
    {
        budget += message.Body.Length + message.From.Length + message.Subject.Length + 32;
        if (budget > MaxConversationChars) throw Incomplete();
        messages.Add(message);
    }

    public static AccountProviderException Incomplete() => new(AccountProviderFailure.Incomplete);

}
