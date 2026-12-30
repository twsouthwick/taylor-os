using Microsoft.EntityFrameworkCore;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Media;
using TayOs.Plugins;

namespace TayOs.Provider.Jellyfin;

public static class JellyfinExtensions
{
    extension(ITayOsBuilder builder)
    {
        public ITayOsBuilder AddJellyfin() =>
            builder.AddDbModelPlugin<JellyfinAccountModel>()
                .AddCredentialAccountProvider<JellyfinAccountProvider, JellyfinAccountRow>(
                    JellyfinAccountProvider.ProviderKind, JellyfinAccountProvider.Fields,
                    description: "Connect your Jellyfin user with read-only access in Taylor OS.", capabilities: [])
                .AddCredentialGrantArea(JellyfinAccountProvider.ProviderKind.Id, MediaAccountAccess.ReadId,
                    typeof(ICredentialConnectionCheck))
                .AddFeatureProvider<IAccountFeatureContext, JellyfinAccountLink>();
    }
}

internal sealed class JellyfinAccountRow : CredentialAccountRow;

internal sealed class JellyfinAccountModel : IDbModelBuilderPlugin
{
    public string Name => "jellyfin";
    public string Schema => "jellyfin";

    public void Configure(ModelBuilder modelBuilder) => ProviderAccountRow.Configure(modelBuilder.Entity<JellyfinAccountRow>());
}
