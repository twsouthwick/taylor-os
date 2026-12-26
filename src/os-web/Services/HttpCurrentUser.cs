using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

public static class HttpCurrentUser
{
    /// <summary>Gets the user the request opened for its signed-in owner.</summary>
    /// <exception cref="UnauthorizedAccessException">The request has no signed-in owner.</exception>
    public static ITayOsUser GetTayOsUser(this HttpContext context) =>
        context.Features.Get<ITayOsUser>()
        ?? throw new UnauthorizedAccessException("A signed-in Taylor OS owner is required.");

    internal static async Task BindAsync(HttpContext context, RequestDelegate next)
    {
        if (OwnerIdentity.GetTayOsUser(context.User) is not { } owner)
        {
            await next(context);
            return;
        }

        var services = context.RequestServices;
        await using var user = await services.GetRequiredService<TayOsUsers>().OpenAsync(owner, context.RequestAborted);
        context.Features.Set<ITayOsUser>(user);
        try
        {
            await next(context);
        }
        finally
        {
            context.Features.Set<ITayOsUser>(null);
        }
    }

    extension(IApplicationBuilder app)
    {
        /// <summary>
        /// Opens the signed-in owner's user for each request, sets it in <c>HttpContext.Features</c> and disposes it after
        /// the request. Add it after authentication.
        /// </summary>
        public IApplicationBuilder UseHttpCurrentUser() => app.Use(BindAsync);
    }
}
