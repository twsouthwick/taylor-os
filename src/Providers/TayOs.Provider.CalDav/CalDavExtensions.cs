using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Tasks;

namespace TayOs.Provider.CalDav;

public static class CalDavExtensions
{
    extension(ITayOsBuilder tayOs)
    {
        public ITayOsBuilder AddCalDav()
        {
            if (tayOs.AccountProviders.Any(provider => provider.Kind.Id == CalDavAccountProvider.ProviderKind.Id))
                return tayOs;

            tayOs.Builder.Services.TryAddSingleton<CalDavCache>();
            return tayOs.AddDbModelPlugin<CalDavAccountModel>()
                .AddCredentialAccountProvider<CalDavAccountProvider, CalDavAccountRow>(CalDavAccountProvider.ProviderKind,
                    CalDavAccountProvider.Fields, description: "Read-only calendars and tasks from a CalDAV account.",
                    capabilities: [typeof(ICalendarReadFeature), typeof(ITaskReadFeature)])
                .AddCredentialAccountAccess(CalDavAccountProvider.ProviderKind.Id, ConnectedAccountAccess.CalendarRead,
                    typeof(ICalendarReadFeature))
                .AddCredentialAccountAccess(CalDavAccountProvider.ProviderKind.Id, ConnectedAccountAccess.TasksRead,
                    typeof(ITaskReadFeature))
                .AddFeatureProvider<IAccountFeatureContext, CalDavAccountFeatures>();
        }
    }
}

internal sealed class CalDavAccountRow : CredentialAccountRow;

internal sealed class CalDavAccountModel : IDbModelBuilderPlugin
{
    public string Name => "caldav";
    public string Schema => "caldav";

    public void Configure(ModelBuilder modelBuilder) => ProviderAccountRow.Configure(modelBuilder.Entity<CalDavAccountRow>());
}
