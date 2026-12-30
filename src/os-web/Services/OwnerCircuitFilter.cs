using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace TayOs.Services;

internal sealed class OwnerCircuitFilter(OwnerSessions sessions) : IHubFilter
{
    private static readonly object ConnectionIdentity = new();
    private static readonly object ConnectionCircuit = new();

    public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        var connection = context.Context;
        if (OwnerCircuitIdentity.Read(connection.User) is not { } identity
            || !sessions.Connect(identity.SessionId, connection))
        {
            throw new HubException("A signed-in Taylor OS owner is required.");
        }

        connection.Items[ConnectionIdentity] = identity;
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
            if (items.TryGetValue(ConnectionIdentity, out var bound) && bound is OwnerCircuitIdentity identity)
            {
                sessions.Disconnect(identity.SessionId, context.Context.ConnectionId,
                    items.TryGetValue(ConnectionCircuit, out var circuit) ? circuit as string : null);
            }
        }
    }

    public async ValueTask<object?> InvokeMethodAsync(
        HubInvocationContext context, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        var connection = context.Context;
        if (!connection.Items.TryGetValue(ConnectionIdentity, out var bound) || bound is not OwnerCircuitIdentity identity
            || !identity.IsActiveFor(connection.User, sessions))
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
            if (!identity.OwnsCircuit(requestedCircuit, sessions))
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

                sessions.RegisterCircuit(newCircuit, identity.OwnerId, identity.SessionId, connection.ConnectionId);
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
            if (OwnerCircuitIdentity.Read(context.User) is not { } identity || !identity.OwnsCircuit(id[0], sessions))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
        }

        await next(context);
    }
}

internal readonly record struct OwnerCircuitIdentity(Guid OwnerId, string SessionId)
{
    public static OwnerCircuitIdentity? Read(ClaimsPrincipal? principal) =>
        principal is not null && OwnerIdentity.GetOwnerId(principal) is Guid owner
        && OwnerSessions.GetSessionId(principal) is { } session
            ? new(owner, session)
            : null;

    public bool IsActiveFor(ClaimsPrincipal? principal, OwnerSessions sessions) =>
        Read(principal) == this && sessions.IsActive(SessionId);

    public bool OwnsCircuit(string? circuitId, OwnerSessions sessions) =>
        circuitId is not null && sessions.OwnsCircuit(circuitId, OwnerId, SessionId);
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
