using TayOs.Models;

namespace TayOs.Services;

internal sealed class CurrentUserScope : ICurrentUser
{
    private Func<TayOsUser>? _getUser;

    public TayOsUser User => Volatile.Read(ref _getUser)?.Invoke()
        ?? throw new UnauthorizedAccessException("A signed-in Taylor OS owner is required.");

    internal void Bind(TayOsUser user) => Bind(() => user);

    internal void BindDatabaseOwner(Guid ownerId) => Bind(TayOsUser.FromDatabaseOwner(ownerId));

    internal void Bind(Func<TayOsUser> getUser)
    {
        if (Interlocked.CompareExchange(ref _getUser, getUser, null) is not null)
        {
            throw new InvalidOperationException("The Taylor OS execution scope is already bound.");
        }
    }

    internal static CurrentUserScope ForTest(Guid ownerId)
    {
        var scope = new CurrentUserScope();
        scope.Bind(TayOsUser.ForTest(ownerId));
        return scope;
    }
}
