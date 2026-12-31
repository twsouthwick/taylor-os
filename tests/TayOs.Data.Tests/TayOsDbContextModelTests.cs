using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace TayOs.Data;

[Trait("Category", "Unit")]
public sealed class TayOsDbContextModelTests
{
    [Fact]
    public void OwnerQueryFiltersBindToTheContextRunningTheQuery()
    {
        // Arrange
        var firstOwner = Guid.NewGuid();
        var secondOwner = Guid.NewGuid();
        using var first = CreateContext(firstOwner);
        using var second = CreateContext(secondOwner);

        // Both contexts share the cached model, which the first context built.
        var firstSql = first.AccountConnections.ToQueryString();

        // Act
        var secondSql = second.AccountConnections.ToQueryString();

        // Assert
        Assert.Contains(firstOwner.ToString(), firstSql);
        Assert.DoesNotContain(secondOwner.ToString(), firstSql);
        Assert.Contains(secondOwner.ToString(), secondSql);
        Assert.DoesNotContain(firstOwner.ToString(), secondSql);
    }

    [Fact]
    public void EveryEntityExceptTheSharedKeyRingsIsOwnerScoped()
    {
        // Arrange
        using var context = CreateContext(Guid.NewGuid());

        // Act
        var model = context.Model;

        // Assert
        foreach (var entityType in model.GetEntityTypes()
            .Where(type => type.ClrType != typeof(DataProtectionKeyRecord) && type.ClrType != typeof(ImageHandleKeyRecord)))
        {
            var ownerPropertyName = entityType.ClrType == typeof(OwnerRecord) ? nameof(OwnerRecord.Id) : nameof(AccountConnection.OwnerId);
            var ownerProperty = entityType.FindProperty(ownerPropertyName);

            Assert.NotNull(ownerProperty);
            Assert.Contains(entityType.GetDeclaredQueryFilters(),
                filter => HasOwnerComparison(filter.Expression?.Body, entityType.ClrType, ownerPropertyName)
                    && (entityType.ClrType == typeof(OwnerRecord) || filter.Key == TayOsDbContextBase.OwnerFilter));
            Assert.True(entityType.FindPrimaryKey()!.Properties.Contains(ownerProperty) || ownerProperty.IsConcurrencyToken,
                $"Tracked updates and deletes must match the owner of {entityType.ClrType.Name}.");
        }
    }

    [Fact]
    public void EveryEntityWithAnOwnerIsAnOwnedEntity()
    {
        // Arrange
        using var context = CreateContext(Guid.NewGuid());

        // Act
        var model = context.Model;

        // Assert
        Assert.All(model.GetEntityTypes().Where(type => type.FindProperty(nameof(IOwnedEntity.OwnerId)) is not null),
            type => Assert.True(typeof(IOwnedEntity).IsAssignableFrom(type.ClrType),
                $"{type.ClrType.Name} has an owner but doesn't implement {nameof(IOwnedEntity)}, so it has no owner filter."));
    }

    private static bool HasOwnerComparison(Expression? expression, Type entity, string propertyName) => expression switch
    {
        BinaryExpression { NodeType: ExpressionType.AndAlso } conjunction =>
            HasOwnerComparison(conjunction.Left, entity, propertyName) || HasOwnerComparison(conjunction.Right, entity, propertyName),
        BinaryExpression { NodeType: ExpressionType.Equal } equal =>
            MatchesOwnerComparison(equal.Left, equal.Right, entity, propertyName)
            || MatchesOwnerComparison(equal.Right, equal.Left, entity, propertyName),
        _ => false
    };

    private static bool MatchesOwnerComparison(Expression owner, Expression context, Type entity, string propertyName) =>
        Unwrap(owner) is MemberExpression { Expression: ParameterExpression parameter } member
        && parameter.Type == entity && member.Member.Name == propertyName
        && Unwrap(context) is MemberExpression contextMember && contextMember.Member.DeclaringType == typeof(TayOsDbContextBase)
        && contextMember.Member.Name == nameof(TayOsDbContext.CurrentOwnerId);

    private static Expression Unwrap(Expression expression) =>
        expression is UnaryExpression { NodeType: ExpressionType.Convert } convert ? convert.Operand : expression;

    private static TayOsDbContext CreateContext(Guid ownerId)
    {
        var options = new DbContextOptionsBuilder<TayOsDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=taylordb")
            .Options;
        var context = new TayOsDbContext(options);
        context.SetOwner(ownerId);
        return context;
    }
}
