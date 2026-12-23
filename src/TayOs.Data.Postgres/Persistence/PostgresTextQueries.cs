using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace TayOs.Data;

internal sealed class PostgresTextQueries : IDatabaseTextQueries
{
    public IQueryable<T> WhereCaseInsensitiveLike<T>(IQueryable<T> rows, string pattern, string? escapeCharacter,
        Expression<Func<T, string>> text, Expression<Func<T, string>>? alternative = null)
    {
        Expression<Func<string, bool>> matches = escapeCharacter is null
            ? value => EF.Functions.ILike(value, pattern)
            : value => EF.Functions.ILike(value, pattern, EF.Constant(escapeCharacter));
        var parameter = text.Parameters[0];
        var predicate = ReplacingExpressionVisitor.Replace(matches.Parameters[0], text.Body, matches.Body);
        if (alternative is not null)
        {
            var other = ReplacingExpressionVisitor.Replace(alternative.Parameters[0], parameter, alternative.Body);
            predicate = Expression.OrElse(predicate, ReplacingExpressionVisitor.Replace(matches.Parameters[0], other, matches.Body));
        }
        return rows.Where(Expression.Lambda<Func<T, bool>>(predicate, parameter));
    }

    public IQueryable<string> CollateStableKeys(IQueryable<string> keys) =>
        keys.Select(key => EF.Functions.Collate(key, "C"));
}
