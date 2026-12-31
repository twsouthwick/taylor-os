using Microsoft.EntityFrameworkCore;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Images;
using TayOs.Photos;
using TayOs.Plugins;

namespace TayOs.Provider.Immich;

public static class ImmichExtensions
{
    extension(ITayOsBuilder tayOs)
    {
        public ITayOsBuilder AddImmich()
        {
            var kind = ImmichAccountProvider.ProviderKind;
            if (tayOs.AccountProviders.Any(provider => provider.Kind.Id == kind.Id))
                return tayOs;

            return tayOs.AddDbModelPlugin<ImmichAccountModel>()
                .AddCredentialAccountProvider<ImmichAccountProvider, ImmichAccountRow>(kind, ImmichAccountProvider.Fields,
                    description: "Connect an Immich server with a read-only API key.", capabilities: [])
                .AddCredentialAccountAccess(kind.Id, PhotosAccountAccess.ReadId, typeof(IPhotosReadFeature),
                    typeof(IPhotoMemoriesFeature), typeof(IPhotoLibraryFeature), typeof(IAccountImageFeature))
                .AddFeatureProvider<IAccountFeatureContext, ImmichAccountFeatures>();
        }
    }
}

internal sealed class ImmichAccountRow : CredentialAccountRow;

internal sealed class ImmichAccountModel : IDbModelBuilderPlugin
{
    public string Name => "immich";
    public string Schema => Name;

    public void Configure(ModelBuilder modelBuilder) =>
        ProviderAccountRow.Configure(modelBuilder.Entity<ImmichAccountRow>());
}
