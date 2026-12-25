using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Provider.Google;

internal sealed class GoogleAccountRow : ProviderAccountRow;

internal sealed class GoogleAccountModel : IDbModelBuilderPlugin
{
    public string Name => "google";
    public string Schema => "google";

    public void Configure(ModelBuilder modelBuilder) => ProviderAccountRow.Configure(modelBuilder.Entity<GoogleAccountRow>());
}
