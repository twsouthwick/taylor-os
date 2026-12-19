using TayOs.Data;

namespace TayOs.Tests.Infrastructure;

internal static class TestUsers
{
    /// <summary>Opens <paramref name="owner"/>'s user-scoped contexts, as a request, circuit or claimed job would.</summary>
    public static IUserDbContextFactory For(this OwnerDatabase database, Guid owner) =>
        new UserDbContextFactory(new TestCurrentUser(owner), database);
}
