using Microsoft.EntityFrameworkCore;
using Npgsql;
using TayOs.Data;

namespace TayOs.Services;

internal sealed class AppUserStore(IDbContextFactory<TayOsDbContext> contextFactory, TimeProvider time)
{
    public async Task<Guid> ResolveAsync(string issuer, string subject, string? email, CancellationToken cancellationToken)
    {
        // Sign-in has a validated external identity but no local owner until this lookup or insert succeeds.
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var identity = db.AppUsers.IgnoreQueryFilters().AsNoTracking()
            .Where(user => user.Issuer == issuer && user.Subject == subject)
            .Select(user => (Guid?)user.OwnerId);
        var existingId = await identity.SingleOrDefaultAsync(cancellationToken);
        if (existingId is Guid ownerId)
        {
            return ownerId;
        }

        // Only a new identity creates an owner; mail aliases and email never participate in linking.
        var newId = Guid.NewGuid();
        db.SetOwner(newId);
        db.Owners.Add(new OwnerRecord { Id = newId, CreatedAtUtc = time.GetUtcNow() });
        db.AppUsers.Add(new AppUser { OwnerId = newId, Issuer = issuer, Subject = subject, Email = email });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return newId;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: TayOsDbContext.AppUserIdentityIndex
        })
        {
            // A simultaneous first sign-in won the insert. EF rolled back this attempt's owner.
            return await identity.SingleAsync(cancellationToken)
                ?? throw new InvalidOperationException("The winning app identity no longer exists.", ex);
        }
    }
}
