using System.Reflection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Components.Panes.Settings;

internal static class SettingsPaneInputs
{
    private static readonly SettingsBuildInfo Build = new(typeof(SettingsPaneInputs).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(attribute => attribute.Key == "GitRevision")?.Value);

    public static IServiceCollection AddSettingsPaneInputs(this IServiceCollection services)
    {
        services.TryAddSingleton(Build);
        return services.AddPaneView<SettingsPaneView>();
    }
}
