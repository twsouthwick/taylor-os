using TayOs.Services;
using TayOs.Services.Agents;
using Xunit;

namespace TayOs.Tests.Unit;

public sealed partial class ProviderBoundaryTests
{
    // Store contracts that module tests replace. Each lives in Core and exchanges only Core and BCL types, so the
    // module's run model stays internal.
    private static readonly Type[] AgentStoreContracts =
    [
        typeof(IAgentScheduleStore), typeof(IDueAgentSchedules), typeof(IPrivateAgentStore), typeof(IPrivateAgentReader),
        typeof(IHiddenBuiltInAgentStore), typeof(IAgentRunRecordStore)
    ];

    [Fact]
    public void AgentStoreContractsExchangeOnlyCoreAndFrameworkTypes()
    {
        // Arrange
        var core = typeof(ITayOsUser).Assembly;

        // Act
        var exchanged = AgentStoreContracts.SelectMany(contract => contract.GetMethods())
            .SelectMany(method => method.GetParameters().Select(parameter => parameter.ParameterType).Append(method.ReturnType))
            .SelectMany(Flatten).Distinct().ToArray();

        // Assert
        Assert.All(AgentStoreContracts, contract => Assert.Same(core, contract.Assembly));
        Assert.All(exchanged, type => Assert.True(type.Assembly == core || type.Assembly == typeof(object).Assembly,
            $"{type.FullName} is from {type.Assembly.GetName().Name}."));
        Assert.All(new[] { typeof(AgentScheduleRow), typeof(PrivateAgentRevisionRow), typeof(SavePrivateAgentRevision) }
            .SelectMany(row => row.GetProperties()).Select(property => property.PropertyType).SelectMany(Flatten),
            type => Assert.Same(typeof(object).Assembly, type.Assembly));
        Assert.All(typeof(AgentRunRecord).GetProperties().Select(property => property.PropertyType).SelectMany(Flatten),
            type => Assert.True(type.Assembly == core || type.Assembly == typeof(object).Assembly, type.FullName));
    }

    private static IEnumerable<Type> Flatten(Type type) =>
        type.HasElementType ? Flatten(type.GetElementType()!)
        : type.IsGenericType ? type.GetGenericArguments().SelectMany(Flatten).Prepend(type.GetGenericTypeDefinition())
        : [type];
}
