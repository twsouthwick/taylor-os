using TayOs.Plugins;

namespace TayOs.Home;

public static class HomeModule
{
    extension(ITayOsBuilder tayOs)
    {
        public ITayOsBuilder AddHome() =>
            tayOs.AddAccountAccessArea(new(HomeAccountAccess.ReadId, "Read home status",
                "See the status of home devices you select, without controlling them.")
            {
                SelectedByDefault = false
            });
    }
}
