using System.Security.Cryptography;
using System.Text;

namespace TayOs.Services;

/// <summary>One thread's validated summary. Subject and summary are shown as generated content, never as instructions.</summary>
public sealed record DigestThread(string Key, string ConnectionAlias, string Subject, bool NeedsYou,
    DateTimeOffset LatestActivityUtc, string ContentHash, string Summary);

/// <summary>A model-proposed topic and the keys of the threads in it, in display order.</summary>
public sealed record DigestTopic(string Title, IReadOnlyList<string> ThreadKeys);

/// <summary>Who a generated action item is asked of, as stated in its thread.</summary>
public enum ActionItemAssignee { Unknown, Me, Other }

/// <summary>
/// A validated action item from one digest thread (#167). It's a suggestion only. <paramref name="Due"/> is set only
/// when the thread's messages state the date. <paramref name="Key"/> is stable for the same action in the same thread.
/// </summary>
public sealed record DigestActionItem(string Key, string ThreadKey, string Action, ActionItemAssignee AskedOf, DateOnly? Due)
{
    /// <summary>A hash of the thread key and the case- and whitespace-normalized action.</summary>
    public static string KeyFor(string threadKey, string action)
    {
        var normalized = string.Join(' ', action.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"message-action.v1\n{threadKey}\n{normalized}")));
    }
}

/// <summary>
/// An owner's validated digest, with the model and prompt version that produced it. <paramref name="OmittedThreads"/>
/// counts qualifying threads left out to keep the prompt bounded.
/// </summary>
public sealed record MessageDigest(Guid JobId, string Model, string PromptVersion, DateTimeOffset GeneratedAtUtc,
    IReadOnlyList<DigestTopic> Topics, IReadOnlyList<DigestThread> Threads, int OmittedThreads = 0)
{
    /// <summary>Action items from the digest's threads, in each thread's reply order.</summary>
    public IReadOnlyList<DigestActionItem> ActionItems { get; init; } = [];
}
