using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using Xunit;

namespace TayOs.Data.Tests;

[Trait("Category", "Unit")]
public sealed class DataBoundaryTests
{
    [Fact]
    public void DataAndItsUnitTestsDoNotReferenceTheWebHostPanesOrAspire()
    {
        var data = typeof(TayOsDbContext).Assembly;
        Assert.Equal("TayOs.Data", data.GetName().Name);
        Assert.All(data.GetTypes(), type => Assert.False(
            type.Namespace?.StartsWith("TayOs.Components", StringComparison.Ordinal) == true, type.FullName));

        var productAndHostReferences = data.GetReferencedAssemblies()
            .Concat(typeof(DataBoundaryTests).Assembly.GetReferencedAssemblies())
            .Select(reference => reference.Name!)
            .Where(name => name.StartsWith("TayOs", StringComparison.Ordinal)
                || name.StartsWith("Aspire", StringComparison.Ordinal)
                || name.Equals("os-web", StringComparison.OrdinalIgnoreCase));
        Assert.All(productAndHostReferences, name => Assert.Contains(name, new[] { "TayOs.Data", "TayOs.Core" }));
    }

    [Fact]
    public void DataAssemblyDiscoversTheExistingMigrationsInOrder()
    {
        using var context = new TayOsDbContext(new DbContextOptionsBuilder<TayOsDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=metadata_only", options => options.UseVector()).Options);
        Assert.Equal(
            [
                "20261216150000_InitialOwnerScopedPersistence",
                "20261217013255_DurableJobs",
                "20261217022853_AddAppUsers",
                "20261217032510_AddConnectedAccounts",
                "20261217035811_AddInboxSync",
                "20261217155454_AddMessageEmbeddings",
                "20261217163606_ProtectDashboardCacheAndRetainHistory",
                "20261217173121_AddNewsSubscriptions",
                "20261217173918_AddConnectionCacheGenerations",
                "20261217180114_AddNewsRefresh",
                "20261217181017_AddNewsArticles",
                "20261217182717_AddOutlookCalendarSnapshots",
                "20261217232556_AddNewsCredentials",
                "20261218002334_AddInboxConversations",
                "20261218004708_AddNewsPublisherSessions",
                "20261218013936_AddInboxCleanup",
                "20261218051818_RemoveOutlookCalendarSnapshots",
                "20261218054754_AddSemanticCleanup",
                "20261218152701_AddMessageDigest",
                "20261218180258_AddMessageActionItems",                "20261218182305_AddAgenticCleanup",
                "20261218185939_AddConnectedAccountCapabilities", "20261218203942_AddNewsOpmlLists",
                "20261219040531_AddNewsPreferences", "20261219052942_AddNewsPublishers",
                "20261219055755_AddCopilotSessions", "20261219063111_AddInboxTriage"
            ],
            context.Database.GetMigrations());
    }
}
