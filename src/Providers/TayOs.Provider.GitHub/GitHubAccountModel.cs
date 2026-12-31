using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Provider.GitHub;

internal sealed class GitHubAccountRow : ProviderAccountRow;

/// <summary>A GitHub account connected with a classic personal access token, kept in the protected credential store.</summary>
internal sealed class GitHubPatAccountRow : CredentialAccountRow;

internal sealed class GitHubAccountModel : IDbModelBuilderPlugin
{
    public string Name => "github";
    public string Schema => "github";

    public void Configure(ModelBuilder modelBuilder)
    {
        ProviderAccountRow.Configure(modelBuilder.Entity<GitHubAccountRow>());
        var pat = modelBuilder.Entity<GitHubPatAccountRow>();
        ProviderAccountRow.Configure(pat);
        pat.ToTable("pat_accounts");
    }
}
