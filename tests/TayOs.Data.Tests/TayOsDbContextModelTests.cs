using Microsoft.EntityFrameworkCore;
using Xunit;

namespace TayOs.Data;

[Trait("Category", "Unit")]
public sealed class TayOsDbContextModelTests
{
    [Fact]
    public void Owner_query_filters_bind_to_the_context_running_the_query()
    {
        var firstOwner = Guid.NewGuid();
        var secondOwner = Guid.NewGuid();
        using var first = CreateContext(firstOwner);
        using var second = CreateContext(secondOwner);

        // Both contexts share the cached model, which the first context built.
        var firstSql = first.Jobs.ToQueryString();
        var secondSql = second.Jobs.ToQueryString();

        Assert.Contains(firstOwner.ToString(), firstSql);
        Assert.DoesNotContain(secondOwner.ToString(), firstSql);
        Assert.Contains(secondOwner.ToString(), secondSql);
        Assert.DoesNotContain(firstOwner.ToString(), secondSql);
    }

    [Fact]
    public void Every_entity_except_data_protection_keys_is_owner_scoped()
    {
        using var context = CreateContext(Guid.NewGuid());

        var unscoped = context.Model.GetEntityTypes()
            .Where(entityType => !entityType.GetDeclaredQueryFilters().Any())
            .Select(entityType => entityType.ClrType)
            .ToList();

        Assert.Equal([typeof(DataProtectionKeyRecord)], unscoped);
    }

    private static TayOsDbContext CreateContext(Guid ownerId)
    {
        var options = new DbContextOptionsBuilder<TayOsDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=taylordb", npgsql => npgsql.UseVector())
            .Options;
        var context = new TayOsDbContext(options);
        context.SetOwner(ownerId);
        return context;
    }
}
