using TayOs.Accounts;

namespace TayOs.Components.Panes;

public interface IPaneFailures
{
    bool IsTransient(Exception exception);
    bool IsSavedDataUnavailable(Exception exception);
}

public sealed record AccountAccessArea(AccountAccessDefinition Definition, IReadOnlyList<string> Scopes, bool IncludesWriteAccess = false)
{
    public string Id => Definition.Id;
    public bool GrantOnly { get; init; }
}
public sealed record AccountProvider(string Label, string ConnectAction, IReadOnlyList<AccountAccessArea> Areas,
    IReadOnlyList<string> SignInScopes, string? PermissionsUrl = null)
{
    public string? ProviderId { get; init; }
    public string? PersonalPermissionsUrl { get; init; }
    public string SignInService { get; init; } = Label;
    public string? AccountTypeHint { get; init; }
    public IReadOnlyList<AccountCredentialField>? CredentialFields { get; init; }
    public bool RequireExplicitAccessSelection { get; init; }
    public string? UnavailableReason { get; init; }

    public bool SupportsSetup(ConnectedAccountAccess access) =>
        new ConnectedAccountAccess(Areas.Where(area => !area.GrantOnly).Select(area => area.Id)).Contains(access);
}
public sealed record PaneAccount(string Alias, string DisplayName, string ProviderLabel, string? ChangeAccessAction, string RemoveAction,
    ConnectedAccountAccess Access, AccountProvider? Provider = null)
{
    public string? ProviderId { get; init; }
    public ConnectedAccountAccess? AddAccess { get; init; }
    public AccountSetupContext? Setup { get; init; }

    /// <summary>The saved credential was rejected, or the account's latest job asked the owner to reconnect it.</summary>
    public bool NeedsReconnect { get; init; }
    public AccountKeyCredential? KeyCredential { get; init; }
    public bool UsesUnencryptedHttp { get; init; }
    public string? CheckConnectionAction { get; init; }
    public bool SavedSignInUnreadable { get; init; }
    public string? CalendarSyncWarning { get; init; }
    public IReadOnlyList<AccountAccessArea>? PreviousAccessAreas { get; init; }
}

public static class AccountAccessText
{
    public static string Summary(ConnectedAccountAccess access, IReadOnlyList<AccountAccessArea>? areas)
    {
        if (areas is null)
            return "Access details unavailable";
        var labels = Choices(areas).Select(choice =>
        {
            var (read, write) = choice;
            if (read.WriteId is null)
                return access.Contains(read.Id) ? read.Label : null;
            var granted = write is not null && access.Contains(write.Id) ? write.SummaryLabel ?? write.Label
                : access.Contains(read.Id) ? read.SummaryLabel ?? "read" : "none";
            return $"{read.GroupLabel ?? read.Label}: {granted}";
        }).OfType<string>().ToArray();
        return labels.Length == 0 ? "No access" : string.Join(" · ", labels);
    }

    internal static IEnumerable<(AccountAccessDefinition Read, AccountAccessDefinition? Write)> Choices(IReadOnlyList<AccountAccessArea> areas)
    {
        var writes = areas.Select(area => area.Definition.WriteId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return areas.Where(area => !writes.Contains(area.Id))
            .Select(area => (area.Definition, areas.FirstOrDefault(write => write.Id == area.Definition.WriteId)?.Definition));
    }

    internal static ConnectedAccountAccess SuggestedRead(IReadOnlyList<AccountAccessArea> areas, ConnectedAccountAccess requested) =>
        new(areas.Where(area => requested.Contains(area.Id) && !area.IncludesWriteAccess
            && areas.All(candidate => candidate.Definition.WriteId != area.Id)).Select(area => area.Id));
}

public interface IAccountsPaneSource
{
    IReadOnlyList<AccountProvider> EnabledProviders { get; }
    IReadOnlyList<AccountProvider> UnavailableProviders => [];
    Task<PaneAccount[]> ListAsync(CancellationToken ct);
}

/// <summary>What Copilot mail jobs send for inference, shown wherever the user can start them.</summary>
public static class CopilotDisclosure
{
    public const string MailData = "Classify and Summarize send GitHub Copilot, under this Taylor OS server's GitHub account, the sender's domain and "
        + "folder names, up to 200 characters of the subject and 1,000 of the synced preview for up to 20 unhandled messages, only the "
        + "message you select, or up to 20 of the latest synced messages in its thread. Sender names and addresses, "
        + "recipients, attachments and message IDs are never sent. Copilot can't use tools or change your mailbox, and its "
        + "summaries and recommendations are only suggestions.";

    public const string MessagesDigest = "Refresh digest sends GitHub Copilot, under this Taylor OS server's GitHub account, up to 200 "
        + "characters of the subject and up to 1,000 characters of each of the latest 3 synced previews and their times for "
        + "each new or changed conversation active in the last 7 days (up to 100 conversations), plus the saved summaries of unchanged "
        + "ones so it can group them. Sender names and addresses, recipients, attachments and message or thread IDs are "
        + "never sent. Copilot can't use tools or change your mailbox. The same request suggests action items, which "
        + "are only suggestions.";

    public const string InboxBriefing = "Refresh briefing sends GitHub Copilot, under this Taylor OS server's GitHub account, up to 200 "
        + "characters of the subject and 700 of the synced preview for up to 40 messages in the Inbox and watched folders, plus their folder names, Taylor OS sections "
        + "and groupings. It does not send provider message IDs, sender fields, attachments or full message bodies. Copilot can't "
        + "use tools or change your mailbox.";

    public const string CleanupChat = "Ask Copilot sends GitHub Copilot, under this Taylor OS server's GitHub account, your request, "
        + "your earlier requests in this chat and your saved cleanup instructions. While it works, Copilot can use only three "
        + "read-only Taylor OS tools to look up mail in this mailbox that needs nothing from you: the sender's address, up to 200 "
        + "characters of the subject and of the synced preview, and the received date. Sender names, recipients, attachments, "
        + "full message bodies and message IDs are never sent. Copilot can only propose a cleanup preview; nothing moves until you "
        + "review and confirm it.";
}

public sealed record MailboxSelection(string Alias, string Status);

public interface IMailboxSelection
{
    Task<MailboxSelection?> LoadAsync(CancellationToken ct);
    Task<MailboxSelection> SelectAsync(string alias, DateTimeOffset selectedAtUtc, CancellationToken ct);
}
