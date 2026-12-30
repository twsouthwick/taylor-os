using System.Security.Claims;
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
        await using var user = await RequestOwner.OpenAsync(context.User,
            (owner, ct) => context.RequestServices.GetRequiredService<TayOsUsers>().OpenAsync(owner, ct),
            context.RequestAborted);
        if (user is null)
        {
            await next(context);
            return;
        }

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

internal static class RequestOwner
{
    public static async ValueTask<IOpenTayOsUser?> OpenAsync(ClaimsPrincipal principal,
        Func<TayOsUser, CancellationToken, ValueTask<IOpenTayOsUser>> open, CancellationToken ct) =>
        OwnerIdentity.GetTayOsUser(principal) is { } owner ? await open(owner, ct) : null;
}
