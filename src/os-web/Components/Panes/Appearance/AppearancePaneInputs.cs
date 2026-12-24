namespace TayOs.Components.Panes.Appearance;

internal static class AppearancePaneInputs
{
    public static IServiceCollection AddAppearancePaneInputs(this IServiceCollection services) =>
        services.AddSettingsSection<AppearanceSection>();
}
