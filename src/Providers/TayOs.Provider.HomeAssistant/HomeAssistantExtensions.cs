using Microsoft.EntityFrameworkCore;
using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Data;
using TayOs.Home;
using TayOs.Plugins;
using TayOs.Tasks;

namespace TayOs.Provider.HomeAssistant;

public static class HomeAssistantExtensions
{
    extension(ITayOsBuilder tayOs)
    {
        public ITayOsBuilder AddHomeAssistant()
        {
            var kind = HomeAssistantAccountProvider.ProviderKind;
            if (tayOs.AccountProviders.Any(provider => provider.Kind.Id == kind.Id))
                return tayOs;

            return tayOs.AddDbModelPlugin<HomeAssistantAccountModel>()
                .AddCredentialAccountProvider<HomeAssistantAccountProvider, HomeAssistantAccountRow>(kind,
                    HomeAssistantAccountProvider.Fields, description: "Connect a Home Assistant server with a long-lived access token.",
                    capabilities: [typeof(ICalendarReadFeature), typeof(ITaskReadFeature)], requireExplicitAccessSelection: true)
                .AddCredentialAccountAccess(kind.Id, CalendarAccountAccess.ReadId, typeof(ICalendarReadFeature),
                    typeof(ICredentialConnectionCheck))
                .AddCredentialAccountAccess(kind.Id, TasksAccountAccess.ReadId, typeof(ITaskReadFeature),
                    typeof(ICredentialConnectionCheck))
                .AddCredentialGrantArea(kind.Id, HomeAccountAccess.ReadId, typeof(ICredentialConnectionCheck))
                .AddFeatureProvider<IAccountFeatureContext, HomeAssistantAccountLink>()
                .AddFeatureProvider<IAccountFeatureContext, HomeAssistantReadLink>();
        }
    }
}

internal sealed class HomeAssistantAccountRow : CredentialAccountRow;

internal sealed class HomeAssistantAccountModel : IDbModelBuilderPlugin
{
    public string Name => "homeassistant";
    public string Schema => Name;

    public void Configure(ModelBuilder modelBuilder) =>
        ProviderAccountRow.Configure(modelBuilder.Entity<HomeAssistantAccountRow>());
}
