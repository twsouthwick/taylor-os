using Microsoft.Extensions.DependencyInjection;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Tests.Infrastructure;

internal static class TestUserOpening
{
    public static async ValueTask<ScopedTayOsUsers.OpenedUser> OpenUserAsync(this IServiceProvider services, Guid owner,
        CancellationToken ct = default) =>
        (ScopedTayOsUsers.OpenedUser)await services.GetRequiredService<IOwnerScopeFactory>().OpenUserAsync(owner, ct);
}
