using TayOs.Components;
using TayOs.Data;
using TayOs.Google;
using TayOs.Models;
using TayOs.Providers.Microsoft;
using TayOs.Rss;
using TayOs.ServiceDefaults;
using TayOs.Services;
using TayOs.Services.News;

namespace TayOs;

internal static class DashboardHost
{
    private static Task Main(string[] args) =>
        Build(WebApplication.CreateBuilder(args), RegisterProviders).RunAsync();

    internal static void RegisterProviders(ITayOsBuilder tayOs) => tayOs.AddMicrosoft().AddGoogle().AddRss();

    internal static WebApplication Build(WebApplicationBuilder builder, Action<ITayOsBuilder> registerProviders,
        Func<string, string?>? readAccountSetting = null)
    {
        builder.AddServiceDefaults();
        builder.AddDashboard();
        builder.TayOs.AddPlatform();
        registerProviders(builder.TayOs);
        // Enables the OAuth schemes of the account providers registered above.
        builder.AddConnectedAccounts(readAccountSetting);
        builder.TayOs.AddNews().AddCalendar().AddMail();

        var app = builder.Build();
        app.UseDashboard();
        app.MapDashboard();
        return app;
    }
}
