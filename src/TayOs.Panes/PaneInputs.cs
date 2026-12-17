namespace TayOs.Components.Panes;

public interface IPaneFailures
{
    bool IsTransient(Exception exception);
    bool IsSavedDataUnavailable(Exception exception);
}

public sealed record AccountProvider(string Id, string Label);
public sealed record PaneAccount(string Id, string Provider, string DisplayName, string ProviderLabel);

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
