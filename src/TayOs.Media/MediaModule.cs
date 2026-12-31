using TayOs.Accounts;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Media;

public static class MediaModule
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Adds the Media read area and <c>user.Media</c>, which reads continue watching and recently added titles on demand
        /// from every account whose provider binds <see cref="IMediaLibraryReader"/>, and the read-only <c>tayos.media</c>
        /// agent tool on the shared account scope. Nothing is saved.
        /// </summary>
        public ITayOsBuilder AddMedia() =>
            builder.AddAccountAccessArea(new(MediaAccountAccess.ReadId, "Read media",
                    "See your media library and viewing activity without changing them.") { GroupLabel = "Media" })
                .AddFeatureProvider<IUserFeatureContext, MediaUserLink>()
                .AddMediaAgentTools();
    }
}
