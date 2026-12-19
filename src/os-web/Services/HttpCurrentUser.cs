using TayOs.Models;

namespace TayOs.Services;

public static class HttpCurrentUser
{
    public static TayOsUser GetTayOsUser(this HttpContext context) =>
        OwnerIdentity.GetTayOsUser(context.User)
        ?? throw new UnauthorizedAccessException("A signed-in Taylor OS owner is required.");

    internal static async Task BindAsync(HttpContext context, RequestDelegate next)
    {
        if (OwnerIdentity.GetTayOsUser(context.User) is { } user)
        {
            context.RequestServices.GetRequiredService<CurrentUserScope>().Bind(user);
        }

        await next(context);
    }
}
