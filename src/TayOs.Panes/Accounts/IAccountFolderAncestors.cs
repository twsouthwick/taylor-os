namespace TayOs.Components.Panes.Accounts;

public interface IAccountFolderAncestors
{
    /// <summary>Finds branches to load to reveal watched folders without querying unrelated branches.</summary>
    Task<IReadOnlySet<string>> FindAsync(string alias, IReadOnlySet<string> watched, IReadOnlySet<string> roots,
        CancellationToken ct);
}
