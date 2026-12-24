using TayOs.Agents;
using TayOs.Components;
using TayOs.Data;
using TayOs.Google;
using TayOs.Models;
using TayOs.News.Rss;
using TayOs.Providers.Microsoft;
using TayOs.ServiceDefaults;
using TayOs.Services;
using TayOs.News;
using TayOs.Tasks;
using TayOs.Today;
using TayOs.Weather;
using TayOs.Weather.Noaa;
using TayOs.Weather.OpenMeteo;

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
            .AddPostgres()
            .AddMicrosoft()
            .AddGoogle()
            .AddRss()
            .AddOpenMeteo()
            .AddNoaa();

        builder.TayOs.AddNews().AddCalendar().AddMail().AddWeather().AddTasks().AddToday().AddAgents();

        var app = builder.Build();
        app.UseDashboard();
        app.MapDashboard();
        return app;
    }
}
