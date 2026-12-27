using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Data;
using TayOs.Plugins;

namespace TayOs.Provider.Ics;

public static class IcsExtensions
{
    extension(ITayOsBuilder tayOs)
    {
        public ITayOsBuilder AddIcs()
        {
            if (tayOs.AccountProviders.Any(provider => provider.Kind.Id == IcsAccountProvider.ProviderKind.Id))
                return tayOs;

            tayOs.Builder.Services.TryAddSingleton<IcsFeedCache>();
            return tayOs.AddDbModelPlugin<IcsAccountModel>()
                .AddCredentialAccountProvider<IcsAccountProvider, IcsAccountRow>(IcsAccountProvider.ProviderKind,
                    [new("link", "Calendar link (HTTPS or webcal)", AccountCredentialFieldKind.Secret)],
                    description: "Read-only calendars from shared calendar links.", capabilities: [typeof(ICalendarReadFeature)])
                .AddCredentialAccountAccess(IcsAccountProvider.ProviderKind.Id, ConnectedAccountAccess.CalendarRead,
                    typeof(ICalendarReadFeature))
                .AddFeatureProvider<IAccountFeatureContext, IcsAccountFeatures>();
        }
    }
}

internal sealed class IcsAccountRow : CredentialAccountRow;

internal sealed class IcsAccountModel : IDbModelBuilderPlugin
{
    public string Name => "ics";
    public string Schema => "ics";

    public void Configure(ModelBuilder modelBuilder) => ProviderAccountRow.Configure(modelBuilder.Entity<IcsAccountRow>());
}
