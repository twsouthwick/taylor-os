using System.Linq.Expressions;

namespace TayOs.Data;

/// <summary>Provider-specific nearest-neighbor ordering and translated vector distance.</summary>
public interface IDatabaseVectorQueries
{
    IOrderedQueryable<T> OrderByCosineDistance<T>(IQueryable<T> rows, Expression<Func<T, float[]>> vector,
        float[] target, int dimensions);

    /// <summary>A database expression for cosine distance. Use only inside a translated query.</summary>
    static double CosineDistance(float[] left, float[] right) =>
        throw new InvalidOperationException("Cosine distance must be translated by the database provider.");
}
