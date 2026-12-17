using System.Text;
using Microsoft.AspNetCore.DataProtection;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

/// <summary>
/// Database-free <see cref="GitHubAuthorizationStore"/> contracts. Owner scoping, reconnect and concurrent refresh
/// are covered against PostgreSQL in <c>TayOs.Data.IntegrationTests</c>.
/// </summary>
[Trait("Category", "Unit")]
public sealed class GitHubAuthorizationStoreTests
{
    private static readonly Guid Alice = Guid.Parse("0f5a6a3c-0000-4000-8000-000000000001");
    private static readonly Guid Bob = Guid.Parse("0f5a6a3c-0000-4000-8000-000000000002");
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly GitHubUserTokens Tokens = new("synthetic-ghu-access", Now.AddHours(8),
        "synthetic-ghr-refresh", Now.AddMonths(6), "Iv1.synthetic");

    [Fact]
    public void TokensRoundTripOnlyForTheSameOwnerAndGitHubUser()
    {
        var protection = new EphemeralDataProtectionProvider();
        var ciphertext = GitHubAuthorizationStore.Protect(protection, Alice, 42, Tokens);

        Assert.DoesNotContain(Tokens.AccessToken, Encoding.UTF8.GetString(ciphertext), StringComparison.Ordinal);
        Assert.Equal(Tokens, GitHubAuthorizationStore.Unprotect(protection, Alice, 42, ciphertext));
        Assert.Null(GitHubAuthorizationStore.Unprotect(protection, Bob, 42, ciphertext));
        Assert.Null(GitHubAuthorizationStore.Unprotect(protection, Alice, 43, ciphertext));
        Assert.Null(GitHubAuthorizationStore.Unprotect(protection, Alice, 42, [1, 2, 3]));
    }

    [Fact]
    public void TokensAreNeverFormattedIntoText()
    {
        var grant = new GitHubGrant(new GitHubAccount(42, "octo-synthetic"), Guid.NewGuid(), Tokens, [], false);

        Assert.DoesNotContain("synthetic-ghu-access", Tokens.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-ghr-refresh", grant.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-ghu-access", grant.ToString(), StringComparison.Ordinal);
    }
}
