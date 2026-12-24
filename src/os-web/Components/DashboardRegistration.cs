using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using TayOs.Cards;
using TayOs.Components.Panes;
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
            builder.AddSignIn();
            builder.Services
                .AddCircuitCurrentUser()
                .AddOwnerCircuitFilter()
                .AddDashboardOrigins()
                .AddPaneNotifications()
                .AddCardImages();
            // Compose panes after all module registrations, but before the container validates their inputs.
            builder.Host.ConfigureContainer<IServiceCollection>((_, services) => services.AddPaneViews());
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
            app.UseWhen(context => HttpMethods.IsGet(context.Request.Method)
                && !context.Request.Path.StartsWithSegments("/_blazor")
                && !context.Request.Path.StartsWithSegments("/auth"),
                branch => branch.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true));
            app.UseDashboardOrigins();
            app.UseAuthentication();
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
            app.MapRazorComponents<App>()
                .AddInteractiveServerRenderMode(options =>
                    options.ConfigureConnection = connection => connection.CloseOnAuthenticationExpiration = true)
                .RequireAuthorization(OwnerIdentity.Policy);
            return app;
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

    internal static void MapCardImages(this IEndpointRouteBuilder endpoints)
    {
        if (!endpoints.ServiceProvider.GetRequiredService<IServiceProviderIsService>().IsService(typeof(CardImageCache)))
            return;

        endpoints.MapGet($"{ICardImageStore.RoutePrefix}/{{key:guid}}", (Guid key, HttpContext context, CardImageCache images) =>
        {
            if (OwnerIdentity.GetOwnerId(context.User) is not Guid owner || images.Read(key, owner) is not { } image)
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
