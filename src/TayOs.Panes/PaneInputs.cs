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

public sealed record MailboxSelection(string Alias, string Status);

public interface IMailboxSelection
{
    MailboxSelection? Load(Guid ownerId);
    MailboxSelection Select(Guid ownerId, string alias, DateTimeOffset selectedAtUtc);
}
