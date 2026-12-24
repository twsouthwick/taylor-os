using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Providers.Microsoft;

internal sealed class MicrosoftAccountRow : ProviderAccountRow;

internal sealed class MicrosoftAccountModel : IDbModelBuilderPlugin
{
    public string Name => "microsoft";
    public string Schema => "microsoft";

    public void Configure(ModelBuilder modelBuilder) => ProviderAccountRow.Configure(modelBuilder.Entity<MicrosoftAccountRow>());
}
