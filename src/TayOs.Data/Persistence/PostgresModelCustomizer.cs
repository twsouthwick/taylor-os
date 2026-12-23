using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Pgvector;

namespace TayOs.Data;

internal sealed class PostgresModelCustomizer(ModelCustomizerDependencies dependencies) : RelationalModelCustomizer(dependencies)
{
    public override void Customize(ModelBuilder modelBuilder, DbContext context)
    {
        base.Customize(modelBuilder, context);
        var hasVector = false;
        foreach (var property in modelBuilder.Model.GetEntityTypes().SelectMany(entity => entity.GetDeclaredProperties()))
        {
            if (property.RemoveAnnotation(DbPropertyStorage.JsonAnnotation) is not null)
            {
                property.SetColumnType("jsonb");
            }
            if (property.ClrType == typeof(Vector))
            {
                property.SetColumnType("vector");
                hasVector = true;
            }
        }
        if (hasVector)
        {
            modelBuilder.HasPostgresExtension("vector");
        }
    }
}
