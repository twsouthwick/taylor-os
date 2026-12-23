using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace TayOs.Agents;

/// <summary>
/// Recognizes temporary PostgreSQL failures, including those EF Core execution strategies wrap in
/// <see cref="InvalidOperationException"/> or <see cref="RetryLimitExceededException"/>.
/// </summary>
internal static class TransientDatabaseFailure
{
    private const int MaxDepth = 16;

    public static bool IsTransient(Exception? exception) => IsTransient(exception, 0);

    private static bool IsTransient(Exception? exception, int depth) => exception switch
    {
        null => false,
        _ when depth > MaxDepth => false,
        OperationCanceledException => false,
        RetryLimitExceededException => true,
        NpgsqlException { IsTransient: true } => true,
        AggregateException aggregate => aggregate.InnerExceptions.Any(inner => IsTransient(inner, depth + 1)),
        _ => IsTransient(exception.InnerException, depth + 1)
    };
}
