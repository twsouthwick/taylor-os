using System.Linq.Expressions;

namespace TayOs.Data;

/// <summary>Provider-specific text matching and collation for translated queries.</summary>
public interface IDatabaseTextQueries
{
    /// <summary>Filters rows whose selected text matches a case-insensitive LIKE pattern.</summary>
    IQueryable<T> WhereCaseInsensitiveLike<T>(IQueryable<T> rows, string pattern, string? escapeCharacter,
        Expression<Func<T, string>> text, Expression<Func<T, string>>? alternative = null);

    /// <summary>Applies the same binary collation to key comparison, distinctness and ordering when paging.</summary>
    IQueryable<string> CollateStableKeys(IQueryable<string> keys);
}
