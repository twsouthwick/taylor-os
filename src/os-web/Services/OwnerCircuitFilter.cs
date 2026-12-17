using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;

namespace TayOs.Services;

internal sealed class OwnerCircuitFilter(IMemoryCache circuits) : IHubFilter
{
    private static readonly object ConnectionOwner = new();

    public async ValueTask<object?> InvokeMethodAsync(
        HubInvocationContext context, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        if (context.Context.User is not { } principal || OwnerIdentity.GetOwnerId(principal) is not Guid ownerId)
        {
            throw new HubException("A signed-in Taylor OS owner is required.");
        }

        var connectionItems = context.Context.Items;
        if (connectionItems.TryGetValue(ConnectionOwner, out var existingOwner) && !Equals(existingOwner, ownerId))
        {
            context.Context.Abort();
            throw new HubException("The circuit owner changed.");
        }

        connectionItems[ConnectionOwner] = ownerId;
        var method = context.HubMethodName;
        if (method is "ConnectCircuit" or "ResumeCircuit"
            && (context.HubMethodArguments.FirstOrDefault() is not string circuitId || !Owns(circuits, ownerId, circuitId)))
        {
            // Match Blazor's normal response for missing circuits without revealing whether the ID exists.
            return method == "ConnectCircuit" ? false : null;
        }

        var result = await next(context);
        if (method is "StartCircuit" or "ResumeCircuit" && result is string { Length: > 0 } newCircuitId)
        {
            circuits.Set((typeof(OwnerCircuitFilter), newCircuitId), ownerId, OidcSignIn.SessionLifetime);
        }

        return result;
    }

    internal static async Task AuthorizeDisconnectAsync(HttpContext context, RequestDelegate next)
    {
        if (string.Equals(context.Request.Path.Value?.TrimEnd('/'), "/_blazor/disconnect", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsPost(context.Request.Method) && context.Request.HasFormContentType)
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            var circuits = context.RequestServices.GetRequiredService<IMemoryCache>();
            if (OwnerIdentity.GetOwnerId(context.User) is not Guid ownerId
                || !form.TryGetValue("circuitId", out var id) || id.Count != 1 || !Owns(circuits, ownerId, id.ToString()))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
        }

        await next(context);
    }

    private static bool Owns(IMemoryCache circuits, Guid ownerId, string circuitId) =>
        circuits.TryGetValue((typeof(OwnerCircuitFilter), circuitId), out Guid registeredOwner) && registeredOwner == ownerId;
}
