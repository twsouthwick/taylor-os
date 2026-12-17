using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services;

/// <summary>
/// Persists the (non-secret) mailbox selection to Postgres via EF Core so the user's explicit
/// choice of mailbox survives an app restart. No credentials live here - only the alias/provider
/// the user picked - since that selection itself must remain an explicit, user-driven choice
/// rather than something Graph auth implicitly restores.
/// </summary>
public sealed class MailboxSelectionStore
{
    private readonly OwnerScopedDbContextFactory _dbContextFactory;

    public MailboxSelectionStore(OwnerScopedDbContextFactory dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;
    }

    public MailboxSelectionState Load(Guid ownerId)
    {
        using var db = _dbContextFactory.CreateDbContext(ownerId);
        db.PreparedMailboxOperations
            .Where(operation => operation.ExpiresAtUtc < DateTimeOffset.UtcNow)
            .ExecuteDelete();
        var account = db.MailboxAccounts.SingleOrDefault(a => a.IsSelected);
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

    public void Save(Guid ownerId, MailboxSelectionState state)
    {
        using var db = _dbContextFactory.CreateDbContext(ownerId);
        using var transaction = db.Database.BeginTransaction(System.Data.IsolationLevel.Serializable);

        // Clear any previously selected account first so the partial unique index on
        // IsSelected never sees two rows selected at once. The owner scope and transaction
        // prevent another owner's selection from being changed.
        foreach (var previouslySelected in db.MailboxAccounts.Where(a => a.IsSelected))
        {
            previouslySelected.IsSelected = false;
        }

        if (!string.IsNullOrWhiteSpace(state.SelectedAlias))
        {
            var account = db.MailboxAccounts.SingleOrDefault(a => a.Alias == state.SelectedAlias);
            if (account is null)
            {
                account = new MailboxAccount
                {
                    OwnerId = ownerId,
                    Alias = state.SelectedAlias,
                    CreatedAtUtc = state.UpdatedAtUtc
                };
                db.MailboxAccounts.Add(account);
            }

            account.Provider = state.Provider;
            account.LastUsedAtUtc = state.UpdatedAtUtc;
            account.IsSelected = true;
        }

        db.SaveChanges();
        transaction.Commit();
    }
}
