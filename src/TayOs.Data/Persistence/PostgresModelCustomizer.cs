using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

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
            if (property.RemoveAnnotation(DbPropertyStorage.IdentityAlwaysAnnotation) is not null)
            {
                property.SetValueGenerationStrategy(NpgsqlValueGenerationStrategy.IdentityAlwaysColumn);
            }
            if (property.RemoveAnnotation(DbPropertyStorage.VectorAnnotation) is not null)
            {
                PostgresVectorQueries.MapVector(property);
                hasVector = true;
            }
        }
        if (hasVector)
        {
            modelBuilder.HasPostgresExtension("vector");
            PostgresVectorQueries.MapDistanceFunctions(modelBuilder, context);
        }
    }
}
