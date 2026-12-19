using TayOs.Data;

namespace TayOs.Services;

internal static class LeaseOwner
{
    /// <summary>Rejects a job lease that doesn't belong to the context's user. Job scopes bind the lease owner as the user.</summary>
    internal static void Require(TayOsDbContext db, JobLease lease)
    {
        if (db.CurrentOwnerId != lease.OwnerId)
        {
            throw new UnauthorizedAccessException("A job lease can only be used by its own user.");
        }
    }
}
