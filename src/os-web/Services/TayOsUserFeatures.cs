using TayOs.Data;
using TayOs.Plugins;

namespace TayOs.Services;

internal static class TayOsUserFeatures
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Builds each user scope's, request's and circuit's <see cref="ITayOsUser"/> through the
        /// <see cref="IUserFeatureContext"/> chain when the scope binds its owner.
        /// </summary>
        public ITayOsBuilder AddUserFeatures()
        {
            builder.Builder.Services.AddTayOsUserHost();
            return builder.AddUserDesign().AddUserPageLayouts().AddUserPages();
        }
    }
}
