namespace TayOs.Mail;

/// <summary>The connection revision and access mail work is fenced on. Members are settable for EF query composition.</summary>
internal sealed record MailGrant
{
    public required string Alias { get; init; }
    public required string Provider { get; init; }
    public Guid Revision { get; init; }
    public long CacheGeneration { get; init; }
    public required string[] AccessIds { get; init; }
    public ConnectedAccountAccess Access => new(AccessIds);
    public bool CanMoveMail { get; init; }

    public bool Equals(MailGrant? other) => other is not null
        && Alias == other.Alias && Provider == other.Provider && Revision == other.Revision
        && CacheGeneration == other.CacheGeneration && Access == other.Access && CanMoveMail == other.CanMoveMail;

    public override int GetHashCode() => HashCode.Combine(Alias, Provider, Revision, CacheGeneration, Access, CanMoveMail);
}

/// <summary>
/// Reads the current owner's connection state for mail work, and resolves the account's bound features. A feature is
/// bound for the grant current when it's resolved; writes stay fenced on the revision read here.
/// </summary>
internal sealed class MailAccounts(ITayOsUser user, MailPlatform platform)
{
    public async Task<MailGrant?> GetGrantAsync(string alias, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        return await platform.Grants(db).SingleOrDefaultAsync(grant => grant.Alias == alias, ct);
    }

    public Task<IConnectedAccount?> ResolveAsync(string alias, CancellationToken ct) =>
        user.ReadAccountAsync(alias, ct);

    public async Task<IConnectedAccount?> BindAsync(MailGrant grant, CancellationToken ct) =>
        (await BindGrantAsync(grant, ct)).Account;

    public async Task<IConnectedAccount?> BindAsync(string alias, Guid revision, CancellationToken ct) =>
        (await user.BindAccountAsync(alias, revision, ct)).Account;

    public Task<(IConnectedAccount? Account, AccountGrantBindingStatus Status)> BindGrantAsync(MailGrant grant, CancellationToken ct) =>
        user.BindAccountAsync(grant.Alias, grant.Revision, ct);

    /// <summary>Makes content cached with the connection's earlier grant unreachable.</summary>
    public async Task InvalidateCacheAsync(string alias, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockOwnerAsync(ct);
        await platform.InvalidateCacheAsync(db, alias, ct);
        await transaction.CommitAsync(ct);
    }
}
