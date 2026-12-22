using TayOs.Mail;

namespace TayOs.Components.Panes.Accounts;

public interface IAccountFolderTree
{
    Task<IReadOnlyList<MailFolder>?> ListSnapshotAsync(string alias, CancellationToken ct);

    /// <summary>Finds branches to load to reveal watched folders without querying unrelated branches.</summary>
    Task<IReadOnlySet<string>> FindAncestorsAsync(string alias, IReadOnlySet<string> watched, IReadOnlySet<string> roots,
        CancellationToken ct);
}
