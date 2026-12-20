namespace TayOs.Mail;

internal sealed class MailboxSelectionStore(IUserDbContextFactory contexts) : IMailboxSelectionStore
{
    public async Task<MailboxSelectionState> LoadAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var connections = db.AccountConnections;
        var selected = await db.MailboxSelections.AsNoTracking()
            .Select(s => new { s.ConnectionAlias, s.UpdatedAtUtc, Provider = connections.Where(a => a.Alias == s.ConnectionAlias)
                .Select(a => a.Provider).FirstOrDefault() })
            .SingleOrDefaultAsync(ct);
        return selected is null ? new MailboxSelectionState() : new MailboxSelectionState
        {
            SelectedAlias = selected.ConnectionAlias,
            Provider = selected.Provider ?? "",
            UpdatedAtUtc = selected.UpdatedAtUtc
        };
    }

    public async Task SaveAsync(MailboxSelectionState state, CancellationToken ct)
    {
        await using var locked = await OwnerLockedDb.OpenAsync(contexts, ct);
        var db = locked.Db;
        var selection = await db.MailboxSelections.SingleOrDefaultAsync(ct);

        if (string.IsNullOrWhiteSpace(state.SelectedAlias))
        {
            if (selection is not null)
            {
                db.MailboxSelections.Remove(selection);
            }
        }
        else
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
            if (selection is not null && selection.ConnectionAlias != state.SelectedAlias)
            {
                // The alias is part of the foreign key, so a different mailbox replaces the row.
                db.MailboxSelections.Remove(selection);
                await db.SaveChangesAsync(ct);
                selection = null;
            }
            if (selection is null)
            {
                db.MailboxSelections.Add(selection = new MailboxSelectionRow { ConnectionAlias = state.SelectedAlias });
            }
            selection.UpdatedAtUtc = state.UpdatedAtUtc;
        }

        await db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
    }
}

internal static class MailboxSelectionRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddMailboxSelection()
        {
            builder.Builder.Services.TryAddScoped<IMailboxSelectionStore, MailboxSelectionStore>();
            return builder;
        }
    }
}
