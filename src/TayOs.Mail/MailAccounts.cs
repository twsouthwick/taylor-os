namespace TayOs.Mail;

/// <summary>The connection revision and access mail work is fenced on. Members are settable for EF query composition.</summary>
internal sealed record MailGrant
{
    public required string Alias { get; init; }
    public required string Provider { get; init; }
    public Guid Revision { get; init; }
    public long CacheGeneration { get; init; }
    public ConnectedAccountAccess Access { get; init; }
    public bool CanMoveMail { get; init; }
}

/// <summary>
/// Reads the current owner's connection state for mail work, and resolves the account's bound features. A feature is
/// bound for the grant current when it's resolved; writes stay fenced on the revision read here.
/// </summary>
internal sealed class MailAccounts(IUserDbContextFactory contexts, MailPlatform platform, ITayOsUser user,
    IConnectedAccountRevisions revisions)
{
    public async Task<MailGrant?> GetGrantAsync(string alias, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await platform.Grants(db).SingleOrDefaultAsync(grant => grant.Alias == alias, ct);
    }

    public Task<IConnectedAccount?> ResolveAsync(string alias, CancellationToken ct) =>
        user.ReadAccountAsync(alias, ct);

    public async Task<IConnectedAccount?> BindAsync(MailGrant grant, CancellationToken ct) =>
        (await BindGrantAsync(grant, ct)).Account;

    public async Task<IConnectedAccount?> BindAsync(string alias, Guid revision, CancellationToken ct) =>
        (await revisions.BindAsync(alias, revision, ct)).Account;

    public Task<(IConnectedAccount? Account, AccountGrantBindingStatus Status)> BindGrantAsync(MailGrant grant, CancellationToken ct) =>
        revisions.BindAsync(grant.Alias, grant.Revision, ct);

    /// <summary>Makes content cached with the connection's earlier grant unreachable.</summary>
    public async Task InvalidateCacheAsync(string alias, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockOwnerAsync(ct);
        await platform.InvalidateCacheAsync(db, alias, ct);
        await transaction.CommitAsync(ct);
    }
}

internal static class MailAccountsRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddMailAccounts()
        {
            builder.Builder.Services.TryAddScoped<MailAccounts>();
            return builder;
        }
    }
}
