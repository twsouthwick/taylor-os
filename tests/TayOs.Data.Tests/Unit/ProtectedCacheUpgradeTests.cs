using Microsoft.AspNetCore.DataProtection;
using TayOs.Data;
using Xunit;

namespace TayOs.Tests;

/// <summary>
/// Database-free sealing rules. Paging through saved rows and removing the pending marker run against PostgreSQL in
/// <c>PersistenceMigrationTests</c>.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ProtectedCacheUpgradeTests
{
    private readonly IDataProtector _protector = new EphemeralDataProtectionProvider().CreateProtector("synthetic");

    [Fact]
    public void LegacyValuesAreSealedWithoutTheirMarker()
    {
        var sealedValue = ProtectedCacheUpgrade.Seal("legacy:Synthetic preview", () => _protector);

        Assert.DoesNotContain("Synthetic preview", sealedValue);
        Assert.Equal("Synthetic preview", _protector.Unprotect(sealedValue!));
        Assert.False(ProtectedCacheUpgrade.IsLegacy(sealedValue));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Already sealed")]
    [InlineData("Legacy:case differs")]
    [InlineData("text that mentions legacy: later")]
    public void OtherValuesAreLeftAsIsWithoutCreatingAProtector(string? value)
    {
        Assert.False(ProtectedCacheUpgrade.IsLegacy(value));
        Assert.Equal(value, ProtectedCacheUpgrade.Seal(value,
            () => throw new InvalidOperationException("Only legacy values need a protector.")));
    }
}
