using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.SignalR;

namespace TayOs.Services;

internal sealed class OwnerCircuitFilter(OwnerSessions sessions) : IHubFilter
{
    private static readonly object ConnectionSession = new();
    private static readonly object ConnectionOwner = new();
    private static readonly object ConnectionCircuit = new();

    public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        var connection = context.Context;
        if (connection.User is not { } principal || OwnerIdentity.GetOwnerId(principal) is not Guid ownerId
            || OwnerSessions.GetSessionId(principal) is not { } sessionId || !sessions.Connect(sessionId, connection))
        {
            throw new HubException("A signed-in Taylor OS owner is required.");
        }

        connection.Items[ConnectionSession] = sessionId;
        connection.Items[ConnectionOwner] = ownerId;
        await next(context);
    }

    public async Task OnDisconnectedAsync(
        HubLifetimeContext context, Exception? exception, Func<HubLifetimeContext, Exception?, Task> next)
    {
        try
        {
            await next(context, exception);
        }
        finally
        {
            var items = context.Context.Items;
            if (items.TryGetValue(ConnectionSession, out var session) && session is string sessionId)
            {
                sessions.Disconnect(sessionId, context.Context.ConnectionId,
                    items.TryGetValue(ConnectionCircuit, out var circuit) ? circuit as string : null);
            }
        }
    }

    public async ValueTask<object?> InvokeMethodAsync(
        HubInvocationContext context, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        var connection = context.Context;
        if (connection.User is not { } principal || OwnerIdentity.GetOwnerId(principal) is not Guid ownerId
            || OwnerSessions.GetSessionId(principal) is not { } sessionId
            || !connection.Items.TryGetValue(ConnectionSession, out var boundSession) || !Equals(boundSession, sessionId)
            || !connection.Items.TryGetValue(ConnectionOwner, out var boundOwner) || !Equals(boundOwner, ownerId)
            || !sessions.IsActive(sessionId))
        {
            // Signed out, expired, or a different session than the one that opened this connection.
            connection.Abort();
            throw new HubException("The Taylor OS session has ended.");
        }

        var method = context.HubMethodName;
        string? requestedCircuit = null;
        if (method is "ConnectCircuit" or "ResumeCircuit")
        {
            requestedCircuit = context.HubMethodArguments.FirstOrDefault() as string;
            if (requestedCircuit is null || !sessions.OwnsCircuit(requestedCircuit, ownerId, sessionId))
            {
                // Match Blazor's normal response for missing circuits without revealing whether the ID exists.
                return method == "ConnectCircuit" ? false : null;
            }
        }

        var result = await next(context);
        switch (method)
        {
            case "StartCircuit" or "ResumeCircuit" when result is string { Length: > 0 } newCircuit:
                if (requestedCircuit is not null)
                {
                    // Resuming consumes the paused circuit; only the replacement ID stays valid.
                    sessions.RemoveCircuit(requestedCircuit);
                }

                sessions.RegisterCircuit(newCircuit, ownerId, sessionId, connection.ConnectionId);
                connection.Items[ConnectionCircuit] = newCircuit;
                break;
            case "ConnectCircuit" when result is true:
                sessions.AttachCircuit(requestedCircuit!, connection.ConnectionId);
                connection.Items[ConnectionCircuit] = requestedCircuit;
                break;
        }

        return result;
    }

    internal static async Task AuthorizeDisconnectAsync(HttpContext context, RequestDelegate next)
    {
        if (string.Equals(context.Request.Path.Value?.TrimEnd('/'), "/_blazor/disconnect", StringComparison.OrdinalIgnoreCase)
            && HttpMethods.IsPost(context.Request.Method) && context.Request.HasFormContentType)
        {
            IFormCollection form;
            try
            {
                form = await context.Request.ReadFormAsync(context.RequestAborted);
            }
            catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException or IOException)
            {
                // Form limits, malformed encodings and truncated multipart bodies are bad requests, as in Blazor's handler.
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            if (!form.TryGetValue("circuitId", out var id) || id.Count != 1 || string.IsNullOrEmpty(id[0]))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var sessions = context.RequestServices.GetRequiredService<OwnerSessions>();
            if (OwnerIdentity.GetOwnerId(context.User) is not Guid ownerId
                || OwnerSessions.GetSessionId(context.User) is not { } sessionId
                || !sessions.OwnsCircuit(id[0]!, ownerId, sessionId))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
        }

        await next(context);
    }
}

internal static class OwnerCircuitFilterExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>Registers SignalR with the hub filter that keeps each circuit to its owner.</summary>
        public IServiceCollection AddOwnerCircuitFilter()
        {
            if (services.Any(d => d.ImplementationType == typeof(OwnerCircuitHubOptions)))
            {
                return services;
            }

            services.AddSignalR();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<HubOptions>, OwnerCircuitHubOptions>());
            return services;
        }
    }

    extension(IApplicationBuilder app)
    {
        /// <summary>Authorizes circuit disconnect requests for the signed-in owner.</summary>
        public IApplicationBuilder UseOwnerCircuitDisconnect() => app.Use(OwnerCircuitFilter.AuthorizeDisconnectAsync);
    }

    private sealed class OwnerCircuitHubOptions : IConfigureOptions<HubOptions>
    {
        public void Configure(HubOptions options) => options.AddFilter<OwnerCircuitFilter>();
    }
}
