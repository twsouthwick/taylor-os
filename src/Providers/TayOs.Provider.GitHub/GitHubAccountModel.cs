using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Provider.GitHub;

internal sealed class GitHubAccountRow : ProviderAccountRow;

internal sealed class GitHubAccountModel : IDbModelBuilderPlugin
{
    public string Name => "github";
    public string Schema => "github";

    public void Configure(ModelBuilder modelBuilder) => ProviderAccountRow.Configure(modelBuilder.Entity<GitHubAccountRow>());
}
