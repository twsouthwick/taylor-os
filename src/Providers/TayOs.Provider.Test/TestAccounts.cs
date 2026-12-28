using Microsoft.EntityFrameworkCore;
using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Data;
using TayOs.Feeds;
using TayOs.Mail;
using TayOs.Services;
using TayOs.Tasks;
using TayOs.Weather;

namespace TayOs.Provider.Test;

internal sealed class TestAccounts : ILocalAccountSource
{
    internal static AccountProviderKind Kind { get; } = new("test-provider", "Test provider");
    internal static IntegrationProvider Provider { get; } = new(Kind.Id, Kind.Label)
    {
        Description = "Sample tasks, mail, calendar, news, and weather without real accounts.",
        Capabilities = [typeof(ITaskReadFeature), typeof(IInboxChangesFeature), typeof(IMessageBodyFeature),
            typeof(ICalendarReadFeature), typeof(IFeedEntriesFeature), typeof(IForecastFeature)],
        DevelopmentOnly = true
    };
    internal const string Alias = "sample:test-provider";
    internal const string DisplayName = "Test provider (sample account)";
    private static readonly Guid Revision = new("e11a67ec-4de4-4602-9b22-f43b3b6202c8");

    internal static IQueryable<ConnectedAccountState> Query(TayOsDbContextBase db)
    {
        var choices = db.Set<TestFeatureChoice>().Where(choice => !choice.ResumeRequired);
        return from connection in db.Set<AccountConnection>()
               where connection.Alias == Alias && connection.Provider == Kind.Id && !connection.ResumeRequired
               let tasks = choices.Any(choice => choice.OwnerId == connection.OwnerId && choice.FeatureId == TestFeature.Tasks.Id)
               let mail = choices.Any(choice => choice.OwnerId == connection.OwnerId && choice.FeatureId == TestFeature.Mail.Id)
               let calendar = choices.Any(choice => choice.OwnerId == connection.OwnerId && choice.FeatureId == TestFeature.Calendar.Id)
               where tasks || mail || calendar
               select new ConnectedAccountState
               {
                   OwnerId = connection.OwnerId, Alias = connection.Alias, DisplayName = DisplayName, Provider = Kind.Id,
                   Revision = Revision, CacheGeneration = 0,
                   Access = (tasks ? ConnectedAccountAccess.TasksRead : 0)
                       | (mail ? ConnectedAccountAccess.MailRead : 0)
                       | (calendar ? ConnectedAccountAccess.CalendarRead : 0)
               };
    }

    public async Task<IReadOnlyList<AccountGrant>> ReadAsync(ITayOsUser user, string? alias, CancellationToken ct)
    {
        if ((alias is not null && alias != Alias) || !await user.Providers.IsEnabledAsync(Kind.Id, ct))
            return [];

        await using var db = await user.Data.CreateDbContextAsync(ct);
        var access = await Query(db).Select(account => account.Access).SingleOrDefaultAsync(ct);
        return access != ConnectedAccountAccess.None
            ? [new AccountGrant(Alias, Kind, Revision, access, DisplayName)
                { ProviderRow = new TestAccountBinding(user) }]
            : [];
    }

    internal static async Task RequireAvailableAsync(ITayOsUser user, TestFeature feature, CancellationToken ct)
    {
        await user.Providers.RequireEnabledAsync(Provider, ct);
        if (!await feature.HasChoiceAsync(user, ct))
            throw new AccountProviderException(AccountProviderFailure.NotFound);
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
        else
        {
            connection.ResumeRequired = false;
        }
    }
}

internal sealed record TestAccountBinding(ITayOsUser User);
