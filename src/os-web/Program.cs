using TayOs.Components;
using TayOs.Data;
using TayOs.Google;
using TayOs.Models;
using TayOs.News.Rss;
using TayOs.Providers.Microsoft;
using TayOs.ServiceDefaults;
using TayOs.Services;
using TayOs.Services.News;

namespace TayOs;

internal static class DashboardHost
{
    private static Task Main(string[] args) => Build(WebApplication.CreateBuilder(args)).RunAsync();

    internal static WebApplication Build(WebApplicationBuilder builder)
    {
        builder.AddServiceDefaults();
        builder.AddDashboard();
        builder.AddConnectedAccounts();

        builder.TayOs.AddPlatform()
            .AddMicrosoft()
            .AddGoogle()
            .AddRss();

        builder.TayOs.AddNews().AddCalendar().AddMail();

        var app = builder.Build();
        app.UseDashboard();
        app.MapDashboard();
        return app;
    }
}
