using Microsoft.EntityFrameworkCore;
namespace TayOs.Data;

/// <summary>
/// Persists the (non-secret) mailbox selection to Postgres via EF Core so the user's explicit
/// choice of mailbox survives an app restart. No credentials live here - only the alias/provider
/// the user picked - since that selection itself must remain an explicit, user-driven choice
/// rather than something Graph auth implicitly restores.
/// </summary>
public interface IMailboxSelectionStore
{
    Task<MailboxSelectionState> LoadAsync(CancellationToken ct);
    Task SaveAsync(MailboxSelectionState state, CancellationToken ct);
}

internal sealed class MailboxSelectionStore(IUserDbContextFactory contexts) : IMailboxSelectionStore
{
    public async Task<MailboxSelectionState> LoadAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        var account = await db.AccountConnections.SingleOrDefaultAsync(a => a.IsSelected, ct);
        if (account is null)
        {
            return new MailboxSelectionState();
        }

        return new MailboxSelectionState
        {
            SelectedAlias = account.Alias,
            Provider = account.Provider,
            UpdatedAtUtc = account.LastUsedAtUtc ?? account.CreatedAtUtc
        };
    }

    public async Task SaveAsync(MailboxSelectionState state, CancellationToken ct)
    {
        await using var locked = await contexts.CreateOwnerLockedAsync(ct);
        var db = locked.Db;

        // Execute before SaveChanges: EF need not order tracked updates to satisfy the partial index.
        await db.AccountConnections.Where(a => a.IsSelected && a.Alias != state.SelectedAlias)
            .ExecuteUpdateAsync(update => update.SetProperty(a => a.IsSelected, false), ct);

        if (!string.IsNullOrWhiteSpace(state.SelectedAlias))
        {
            var account = await db.AccountConnections.SingleOrDefaultAsync(a => a.Alias == state.SelectedAlias, ct);
            if (account is null)
            {
                account = new AccountConnection
                {
                    Alias = state.SelectedAlias,
                    CreatedAtUtc = state.UpdatedAtUtc
                };
                db.AccountConnections.Add(account);
            }

            account.Provider = state.Provider;
            account.LastUsedAtUtc = state.UpdatedAtUtc;
            account.IsSelected = true;
        }

        await db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
    }
}
