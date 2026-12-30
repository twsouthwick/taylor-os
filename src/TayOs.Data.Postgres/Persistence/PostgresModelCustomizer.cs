using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

namespace TayOs.Data;

internal sealed class PostgresModelCustomizer(ModelCustomizerDependencies dependencies) : RelationalModelCustomizer(dependencies)
{
    public override void Customize(ModelBuilder modelBuilder, DbContext context)
    {
        base.Customize(modelBuilder, context);
        // EF translates collection membership on mapped properties, but not after the account-state union.
        var mappings = context.GetService<IRelationalTypeMappingSource>();
        var integer = mappings.FindMapping(typeof(int));
        var boolean = mappings.FindMapping(typeof(bool));
        modelBuilder.HasDbFunction(typeof(ConnectedAccountState).GetMethod(nameof(ConnectedAccountState.HasAccess))!)
            // A missing element produces NULL even when neither argument is null.
            .HasTranslation(args => new SqlUnaryExpression(ExpressionType.NotEqual,
                new SqlFunctionExpression("array_position", [args[0], new CollateExpression(args[1], "C")],
                    nullable: true, argumentsPropagateNullability: [false, false], typeof(int), integer),
                typeof(bool), boolean));
        var hasVector = false;
        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            if (entity.RemoveAnnotation(DbPropertyStorage.RowVersionAnnotation) is not null)
            {
                var version = entity.AddProperty("xmin", typeof(uint));
                version.IsConcurrencyToken = true;
                version.ValueGenerated = ValueGenerated.OnAddOrUpdate;
            }
        }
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
            if (property.RemoveAnnotation(DbPropertyStorage.OrdinalCollationAnnotation) is not null)
            {
                property.SetCollation("C");
            }
        }
        if (hasVector)
        {
            modelBuilder.HasPostgresExtension("vector");
            PostgresVectorQueries.MapDistanceFunctions(modelBuilder, context);
        }
    }
}
