using Microsoft.EntityFrameworkCore;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Provider.Test;

internal sealed class TestAccounts : ILocalAccountSource
{
    internal static AccountProviderKind Kind { get; } = new("test-provider", "Test provider");
    internal static IntegrationProvider Provider { get; } = new(Kind.Id, Kind.Label);
    internal const string Alias = "sample:test-provider";
    internal const string DisplayName = "Test provider (sample account)";
    private static readonly Guid Revision = new("e11a67ec-4de4-4602-9b22-f43b3b6202c8");

    internal static IQueryable<ConnectedAccountState> Query(TayOsDbContextBase db) =>
        db.Set<AccountConnection>().Where(connection => connection.Alias == Alias && connection.Provider == Kind.Id &&
            db.Set<TestFeatureChoice>().Any(choice => choice.OwnerId == connection.OwnerId && choice.FeatureId == TestFeature.Tasks.Id))
        .Select(connection => new ConnectedAccountState
        {
            OwnerId = connection.OwnerId, Alias = connection.Alias, DisplayName = DisplayName, Provider = Kind.Id,
            Revision = Revision, Access = ConnectedAccountAccess.TasksRead, CacheGeneration = 0
        });

    public async Task<IReadOnlyList<AccountGrant>> ReadAsync(ITayOsUser user, string? alias, CancellationToken ct)
    {
        if ((alias is not null && alias != Alias) || !await user.Providers.IsEnabledAsync(Kind.Id, ct))
            return [];

        await using var db = await user.Data.CreateDbContextAsync(ct);
        return await Query(db).AnyAsync(ct)
            ? [new AccountGrant(Alias, Kind, Revision, ConnectedAccountAccess.TasksRead, DisplayName)
                { ProviderRow = new TestAccountBinding(user) }]
            : [];
    }

    internal static async Task EnsureConnectionAsync(TayOsDbContextBase db, Guid owner, TimeProvider clock, CancellationToken ct)
    {
        var connections = db.Set<AccountConnection>();
        var connection = await connections.SingleOrDefaultAsync(connection => connection.Alias == Alias, ct);
        if (connection is null)
        {
            connections.Add(new AccountConnection
            {
                OwnerId = owner, Alias = Alias, Provider = Kind.Id, DisplayName = DisplayName, CreatedAtUtc = clock.GetUtcNow()
            });
        }
        else if (connection.Provider != Kind.Id)
        {
            throw new InvalidOperationException("The sample account alias is already in use.");
        }
    }
}

internal sealed record TestAccountBinding(ITayOsUser User);
