using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace TayOs.Data;

/// <summary>Saved data couldn't be read or written. Panes show it as saved data being unavailable.</summary>
public sealed class PersistenceAccessException(Exception cause) : Exception("Unable to access saved data.", cause)
{
    public static bool IsWriteConflict(Exception exception) => exception is DbUpdateConcurrencyException;

    public static bool IsDatabaseAccessFailure(Exception exception) =>
        exception is DbException or DbUpdateException or TimeoutException or RetryLimitExceededException
        || exception is InvalidOperationException { InnerException: DbException or TimeoutException };

    /// <summary>Runs a store operation and reports database access failures as <see cref="PersistenceAccessException"/>.</summary>
    public static async Task<T> TranslateAsync<T>(Func<Task<T>> operation)
    {
        try
        {
            return await operation();
        }
        catch (Exception ex) when (IsDatabaseAccessFailure(ex))
        {
            throw new PersistenceAccessException(ex);
        }
    }
}
