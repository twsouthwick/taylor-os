using TayOs.Data;
using TayOs.Services;

namespace TayOs.Tests.Infrastructure;

/// <summary>Binds a synthetic owner's user scope, as a request, circuit or claimed job would.</summary>
internal static class TestUsers
{
    public static ICurrentUser User(Guid owner) => CurrentUserScope.ForTest(owner);

    public static IUserDbContextFactory For(this OwnerDatabase database, Guid owner) =>
        new UserDbContextFactory(User(owner), database);
}
