using TayOs.Pages;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests.Unit;

public sealed partial class ProviderBoundaryTests
{
    // Store contracts that the platform's user page tests replace. Each lives in Core and exchanges only Core and BCL types,
    // so the database rows stay internal to TayOs.Data.
    private static readonly Type[] PageStoreContracts =
        [typeof(IUserPageStore), typeof(IUserPageReader), typeof(IUserPageWriter), typeof(IDashboardPreferenceStore)];

    [Fact]
    public void PageStoreContractsExchangeOnlyCoreAndFrameworkTypes()
    {
        // Arrange
        var core = typeof(ITayOsUser).Assembly;

        // Act
        var exchanged = PageStoreContracts.SelectMany(contract => contract.GetMethods())
            .SelectMany(method => method.GetParameters().Select(parameter => parameter.ParameterType).Append(method.ReturnType))
            .SelectMany(Flatten).Distinct().ToArray();

        // Assert
        Assert.All(PageStoreContracts, contract => Assert.Same(core, contract.Assembly));
        Assert.All(exchanged, type => Assert.True(type.Assembly == core || type.Assembly == typeof(object).Assembly,
            $"{type.FullName} is from {type.Assembly.GetName().Name}."));
        Assert.All(new[] { typeof(SavedPage), typeof(SavedDashboardPreferences) }
            .SelectMany(row => row.GetProperties()).Select(property => property.PropertyType).SelectMany(Flatten)
            .Where(type => type != typeof(SavedDashboardPreferences)),
            type => Assert.Same(typeof(object).Assembly, type.Assembly));
    }
}
