using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Npgsql.EntityFrameworkCore.PostgreSQL.Query.Expressions.Internal;
using Pgvector;

namespace TayOs.Data;

internal sealed class PostgresVectorQueries : IDatabaseVectorQueries
{
    private static readonly ValueConverter<float[], Vector> VectorConverter =
        new(values => new Vector(values), vector => vector.ToArray());

    private static readonly ValueComparer<float[]> VectorComparer = new(
        (left, right) => ReferenceEquals(left, right) || left != null && right != null && left.SequenceEqual(right),
        values => values.Aggregate(0, (hash, value) => HashCode.Combine(hash, value)),
        values => values.ToArray());

    public IOrderedQueryable<T> OrderByCosineDistance<T>(IQueryable<T> rows, Expression<Func<T, float[]>> vector,
        float[] target, int dimensions)
    {
        Expression<Func<float[], double>> distance = dimensions == 1536
            ? value => IndexedCosineDistance(value, target)
            : value => IDatabaseVectorQueries.CosineDistance(value, target);
        var body = ReplacingExpressionVisitor.Replace(distance.Parameters[0], vector.Body, distance.Body);
        return rows.OrderBy(Expression.Lambda<Func<T, double>>(body, vector.Parameters));
    }

    internal static void MapVector(IMutableProperty property)
    {
#pragma warning disable CS0618 // Replace the array's inferred primitive collection mapping with a scalar vector conversion.
        property.SetElementType(null);
#pragma warning restore CS0618
        property.SetColumnType("vector");
        property.SetValueConverter(VectorConverter);
        property.SetValueComparer(VectorComparer);
    }

    internal static void MapDistanceFunctions(ModelBuilder model, DbContext context)
    {
        var mappings = context.GetService<IRelationalTypeMappingSource>();
        var distanceMapping = mappings.FindMapping(typeof(double))!;
        var vectorMapping = (RelationalTypeMapping)mappings.FindMapping(typeof(Vector))!.WithComposedConverter(VectorConverter);
        var indexedMapping = vectorMapping.WithStoreTypeAndSize("vector(1536)", null);

        model.HasDbFunction(typeof(IDatabaseVectorQueries).GetMethod(nameof(IDatabaseVectorQueries.CosineDistance))!)
            .HasTranslation(args => Distance(args, indexed: false));
        Expression<Func<double>> indexed = () => IndexedCosineDistance(null!, null!);
        model.HasDbFunction(indexed).HasTranslation(args => Distance(args, indexed: true));

        SqlExpression Distance(IReadOnlyList<SqlExpression> args, bool indexed)
        {
            var left = indexed
                ? new SqlUnaryExpression(ExpressionType.Convert, args[0], args[0].Type, indexedMapping)
                : args[0];
            var right = args[1] is SqlParameterExpression parameter ? parameter.ApplyTypeMapping(vectorMapping) : args[1];
#pragma warning disable EF1001 // Npgsql's SQL generator renders custom infix operators through this expression.
            return new PgUnknownBinaryExpression(left, right, "<=>", typeof(double), distanceMapping);
#pragma warning restore EF1001
        }
    }

    private static double IndexedCosineDistance(float[] left, float[] right) =>
        throw new InvalidOperationException("Indexed cosine distance must be translated by PostgreSQL.");
}
