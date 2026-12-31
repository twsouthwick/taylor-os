using TayOs.Accounts;
using TayOs.Plugins;

namespace TayOs.Media;

public static class MediaModule
{
    extension(ITayOsBuilder builder)
    {
        public ITayOsBuilder AddMedia() =>
            builder.AddAccountAccessArea(new(MediaAccountAccess.ReadId, "Read media",
                "See your media library and viewing activity without changing them.") { GroupLabel = "Media" });
    }
}
