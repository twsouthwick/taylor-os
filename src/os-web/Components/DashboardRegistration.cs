using TayOs.Components.Panes;
using TayOs.Components.Panes.AgentRuns;
using TayOs.ServiceDefaults;
using TayOs.Services;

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
        public WebApplicationBuilder AddDashboard(bool includeMail = true, bool includeCalendar = true, bool includeNews = true)
        {
            if (builder.Services.Any(d => d.ServiceType == typeof(DashboardMarker)))
            {
                return builder;
            }

            builder.Services.AddSingleton<DashboardMarker>();
            builder.Services.AddRazorComponents()
                .AddInteractiveServerComponents();
            builder.AddSignIn();
            builder.TayOs.AddAgentSourceChoices().AddPrivateAgentsPaneInputs().AddAgentSchedulesPaneInputs();
            builder.Services
                .AddCircuitCurrentUser()
                .AddOwnerCircuitFilter()
                .AddDashboardOrigins()
                .AddPaneNotifications()
                .AddCardImages()
                .AddPaneViews(includeMail, includeCalendar,
                    includeWeather: builder.Configuration.GetValue<bool>("Weather:AllowNonCommercialOpenMeteo"),
                    includeNews: includeNews);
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
            app.MapRazorComponents<App>()
                .AddInteractiveServerRenderMode(options =>
                    options.ConfigureConnection = connection => connection.CloseOnAuthenticationExpiration = true)
                .RequireAuthorization(OwnerIdentity.Policy);
            return app;
        }
    }

    private sealed class DashboardMarker;
}
