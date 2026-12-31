using Microsoft.AspNetCore.Components.Endpoints;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Net.Http.Headers;
using TayOs.Cards;
using TayOs.Components.Panes;
using TayOs.Plugins;
using TayOs.ServiceDefaults;
using TayOs.Services;
using TayOs.Weather;

namespace TayOs.Components;

/// <summary>The Blazor dashboard host: its services, request pipeline and endpoints.</summary>
internal static class DashboardRegistration
{
    extension(WebApplicationBuilder builder)
    {
        /// <summary>
        /// Registers the interactive dashboard, owner sign-in, circuits and the registered panes. Exclude a module's panes
        /// when the host doesn't add that module.
        /// </summary>
        public WebApplicationBuilder AddDashboard()
        {
            if (builder.Services.Any(d => d.ServiceType == typeof(DashboardMarker)))
            {
                return builder;
            }

            builder.Services.AddSingleton<DashboardMarker>();
            builder.Services.AddRazorComponents()
                .AddInteractiveServerComponents();
            builder.Services
                .AddSignIn(builder.Configuration)
                .AddCircuitCurrentUser()
                .AddOwnerCircuitFilter()
                .AddDashboardOrigins(builder.Configuration)
                .AddPaneNotifications()
                .AddCardImages()
                .AddDesignStyles();
            // Compose panes after all module registrations, but before the container validates their inputs.
            builder.Host.ConfigureContainer<IServiceCollection>((_, services) =>
            {
                services.AddPaneViews();
                builder.TayOs.AddPaneInputLinks();
            });
            return builder;
        }
    }

    extension(WebApplication app)
    {
        /// <summary>Adds the dashboard's middleware, in order.</summary>
        public WebApplication UseDashboard()
        {
            if (!app.Environment.IsDevelopment())
            {
                app.UseExceptionHandler("/Error", createScopeForErrors: true);
            }
            app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
            app.Use((context, next) =>
            {
                if ((!HttpMethods.IsGet(context.Request.Method) || context.Request.Path.StartsWithSegments("/_blazor")
                    || context.Request.Path.StartsWithSegments("/auth"))
                    && context.Features.Get<IStatusCodePagesFeature>() is { } statusPages)
                {
                    statusPages.Enabled = false;
                }
                return next(context);
            });
            app.UseDashboardOrigins();
            app.UseAuthentication();
            // Unregistered paths should be 404s, not challenges from the dashboard catch-all.
            app.Use(async (context, next) =>
            {
                if (IsDashboardPage(context.GetEndpoint()))
                {
                    var path = context.Request.Path.ToUriComponent();
                    var routes = context.RequestServices.GetRequiredService<PaneRoutes>();
                    if (routes.Match(path.Length == 0 ? "" : path[1..]) is null)
                    {
                        context.Response.StatusCode = StatusCodes.Status404NotFound;
                        return;
                    }
                }
                await next(context);
            });
            app.UseHttpCurrentUser();
            app.UseAuthorization();
            app.UseAntiforgery();
            app.UseOwnerCircuitDisconnect();
            return app;
        }

        /// <summary>Maps the health, sign-in, account, export and dashboard endpoints.</summary>
        public WebApplication MapDashboard()
        {
            app.MapDefaultEndpoints();
            app.MapStaticAssets();
            app.MapSignIn();
            app.MapConnectedAccounts();
            app.MapCopilotSessionExport(OwnerIdentity.Policy);
            app.MapRadarImages();
            app.MapCardImages();
            app.MapAccountImages();
            app.MapCachedImages();
            app.MapRazorComponents<App>()
                .AddInteractiveServerRenderMode(options =>
                    options.ConfigureConnection = connection => connection.CloseOnAuthenticationExpiration = true)
                .RequireAuthorization(OwnerIdentity.Policy);
            ValidatePaneRoutes(app);
            return app;
        }
    }

    private static bool IsDashboardPage(Endpoint? endpoint) =>
        endpoint?.Metadata.GetMetadata<ComponentTypeMetadata>()?.Type == typeof(Pages.Home);

    internal static void ValidatePaneRoutes(IEndpointRouteBuilder endpoints)
    {
        using var scope = endpoints.ServiceProvider.CreateScope();
        var panes = scope.ServiceProvider.GetRequiredService<PaneRoutes>();
        foreach (var prefix in new[] { "_content", "_framework", "_blazor", "auth", "signin-oidc", "signout-callback-oidc", "signout-oidc" })
            panes.ValidateReservedRoute([prefix], prefix: true);

        foreach (var endpoint in endpoints.DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>())
        {
            if (IsDashboardPage(endpoint))
                continue;
            var segments = endpoint.RoutePattern.PathSegments;
            var parts = segments.Select(segment => segment.Parts is [RoutePatternLiteralPart literal] ? literal.Content : null).ToArray();
            if (parts.Length > 0 && parts[0] is not null)
                panes.ValidateReservedRoute(parts);
        }
    }

    internal static void MapRadarImages(this IEndpointRouteBuilder endpoints)
    {
        if (!endpoints.ServiceProvider.GetRequiredService<IServiceProviderIsService>().IsService(typeof(IRadarImageReader)))
            return;

        endpoints.MapGet($"{IRadarImageReader.RoutePrefix}/{{key:guid}}", (Guid key, HttpContext context, IRadarImageReader images) =>
        {
            if (images.ReadCachedPng(key) is not { } png)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "private, no-cache";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Bytes(png, "image/png", entityTag: new EntityTagHeaderValue($"\"{key:D}\""));
        }).RequireAuthorization(OwnerIdentity.Policy).WithMetadata(new SkipStatusCodePagesAttribute());
    }

    /// <summary>
    /// Maps each registered <see cref="ICachedImageReader"/> under its own prefix. Only signed-in owners can read, and only
    /// bytes that still sniff as a supported raster image are served.
    /// </summary>
    internal static void MapCachedImages(this IEndpointRouteBuilder endpoints)
    {
        var prefixes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reader in endpoints.ServiceProvider.GetServices<ICachedImageReader>())
        {
            var prefix = reader.RoutePrefix;
            if (!CachedImageReaderExtensions.IsValidRoutePrefix(prefix) || !prefixes.Add(prefix))
                throw new InvalidOperationException($"The cached image route prefix '{prefix}' is invalid or already mapped.");

            endpoints.MapGet($"{prefix}/{{key:guid}}", (Guid key, HttpContext context) =>
            {
                if (reader.Read(key) is not { } image || ImageSignature.Sniff(image.Bytes.Span) is not { } contentType
                    || !string.Equals(contentType, image.ContentType, StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.Headers.CacheControl = "no-store";
                    return Results.NotFound();
                }

                context.Response.Headers.CacheControl = "private, no-cache";
                context.Response.Headers.XContentTypeOptions = "nosniff";
                context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
                return Results.Bytes(image.Bytes, contentType, entityTag: new EntityTagHeaderValue($"\"{key:D}\""));
            }).RequireAuthorization(OwnerIdentity.Policy).WithMetadata(new SkipStatusCodePagesAttribute());
        }
    }

    internal static void MapCardImages(this IEndpointRouteBuilder endpoints)
    {
        if (!endpoints.ServiceProvider.GetRequiredService<IServiceProviderIsService>().IsService(typeof(CardImageCache)))
            return;

        endpoints.MapGet($"{ICardImageStore.RoutePrefix}/{{key:guid}}", (Guid key, HttpContext context, CardImageCache images) =>
        {
            if (images.Read(key, context.GetTayOsUser().Id) is not { } image)
            {
                context.Response.Headers.CacheControl = "no-store";
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "private, no-cache";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            return Results.Bytes(image.Bytes, image.ContentType, entityTag: new EntityTagHeaderValue($"\"{key:D}\""));
        }).RequireAuthorization(OwnerIdentity.Policy).WithMetadata(new SkipStatusCodePagesAttribute());
    }

    private sealed class DashboardMarker;
}
