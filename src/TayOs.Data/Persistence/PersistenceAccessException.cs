using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace TayOs.Data;

internal sealed class PersistenceAccessException(Exception cause) : Exception("Unable to access saved data.", cause)
{
    internal static bool IsWriteConflict(Exception exception) => exception is DbUpdateConcurrencyException;

    internal static bool IsNonTransientWriteFailure(Exception exception) =>
        exception is DbUpdateException && !TransientDatabaseFailure.IsTransient(exception);

    internal static async Task<T> TranslateAsync<T>(Func<Task<T>> operation)
    {
        try
        {
            return await operation();
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException or TimeoutException or RetryLimitExceededException
            || ex is InvalidOperationException { InnerException: DbException or TimeoutException })
        {
            throw new PersistenceAccessException(ex);
        }
    }
}
