namespace TayOs.Components.Panes;

public interface IPaneFailures
{
    bool IsTransient(Exception exception);
    bool IsSavedDataUnavailable(Exception exception);
}

public sealed record AccountProvider(string Label, string ConnectAction);
public sealed record PaneAccount(string DisplayName, string ProviderLabel, string? ReconnectAction, string RemoveAction);

public interface IAccountsPaneSource
{
    IReadOnlyList<AccountProvider> EnabledProviders { get; }
    Task<PaneAccount[]> ListAsync(Guid ownerId, CancellationToken ct);
}

/// <summary>The owner's GitHub authorization for Copilot, without tokens. <c>Login</c> is null when not connected.</summary>
public sealed record PaneCopilotAuthorization(bool Configured, string? Login, bool ReconnectRequired);

public interface ICopilotAuthorizationPaneSource
{
    string ConnectAction { get; }
    string DisconnectAction { get; }
    Task<PaneCopilotAuthorization> GetAsync(Guid ownerId, CancellationToken ct);
}

/// <summary>What Copilot mail jobs send for inference, shown wherever the user can start or authorize them.</summary>
public static class CopilotDisclosure
{
    public const string MailData = "Classify and Summarize send GitHub Copilot, under your own GitHub account, the sender's domain and "
        + "up to 200 characters of the subject and 1,000 of the synced preview for up to 20 unhandled messages, or only the "
        + "message you select. Sender names and addresses, recipients and attachments are never sent. Copilot can't use tools "
        + "or change your mailbox, and its results are only suggestions.";
}

public sealed record MailboxSelection(string Alias, string Status);

public interface IMailboxSelection
{
    MailboxSelection? Load(Guid ownerId);
    MailboxSelection Select(Guid ownerId, string alias, DateTimeOffset selectedAtUtc);
}
