using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Google;
using TayOs.Plugins;
using TayOs.Providers.Microsoft;
using TayOs.Services;

namespace TayOs.Tests.Infrastructure;

internal static class TestAccountProviders
{
    public const string GoogleCalendarClient = "GoogleCalendarProvider";
    public const string GraphCalendarClient = "GraphCalendarProvider";
    public const string GraphCalendarWriteClient = "GraphCalendarChanges";

    public static void RegisterTestAccountProviders(this IHostApplicationBuilder builder) =>
        builder.TayOs.AddMicrosoft().AddGoogle();

    /// <summary>The Outlook provider kind, as its public registration supplies it.</summary>
    public static AccountProviderKind GraphKind => Settings().Kind(ConnectedAccountProviders.Graph)!;

    public static ConnectedAccountSettings Settings(Func<string, string?>? read = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.RegisterTestAccountProviders();
        return new ConnectedAccountSettings(builder.TayOs.AccountProviders, read ?? (_ => null));
    }

    public static void AddTestGoogle(this IServiceCollection services) => services.AddPlugin(tayOs => tayOs.AddGoogle());

    public static void AddTestMicrosoft(this IServiceCollection services) => services.AddPlugin(tayOs => tayOs.AddMicrosoft());

    /// <summary>The Outlook provider's feature list, read through its public registration.</summary>
    public static IReadOnlyCollection<Type> GraphFeatures()
    {
        var services = new ServiceCollection();
        services.AddTestMicrosoft();
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredKeyedService<IAccountProvider>(ConnectedAccountProviders.Graph).SupportedFeatures;
    }

    private static void AddPlugin(this IServiceCollection services, Action<ITayOsBuilder> add)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        var existing = builder.Services.Count;
        add(builder.TayOs);
        // Copy only the plugin registrations so collection-only fixtures don't import a second host's services.
        foreach (var descriptor in builder.Services.Skip(existing))
        {
            services.Add(descriptor);
        }
    }
}
