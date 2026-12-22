using TayOs.Models;

namespace TayOs.Services;

internal sealed class CurrentUserScope : ICurrentUser
{
    private static readonly Func<TayOsUser> SystemScope = () =>
        throw new UnauthorizedAccessException("A system scope has no Taylor OS user.");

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

    internal void MarkSystem() => Bind(SystemScope);

    internal void RequireSystem()
    {
        if (!ReferenceEquals(Volatile.Read(ref _getUser), SystemScope))
        {
            throw new UnauthorizedAccessException("A Taylor OS system scope is required.");
        }
    }
}
