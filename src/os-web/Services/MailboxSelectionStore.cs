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
    private readonly IDbContextFactory<TayOsDbContext> _dbContextFactory;

    public MailboxSelectionStore(IDbContextFactory<TayOsDbContext> dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;
    }

    public MailboxSelectionState Load()
    {
        using var db = _dbContextFactory.CreateDbContext();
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

    public void Save(MailboxSelectionState state)
    {
        using var db = _dbContextFactory.CreateDbContext();

        // Clear any previously selected account first so the partial unique index on
        // IsSelected never sees two rows selected at once.
        foreach (var previouslySelected in db.MailboxAccounts.Where(a => a.IsSelected))
        {
            previouslySelected.IsSelected = false;
        }

        if (!string.IsNullOrWhiteSpace(state.SelectedAlias))
        {
            var account = db.MailboxAccounts.Find(state.SelectedAlias);
            if (account is null)
            {
                account = new MailboxAccount
                {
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
    }
}
