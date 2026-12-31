using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Photos;

public static class PhotosModule
{
    // Hourly checks catch the owner's date changing; each account's memories are read at most once per date.
    internal static readonly TimeSpan SyncInterval = TimeSpan.FromHours(1);

    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Adds the Photos read area and each owner's "On this day" memories in the <c>photos</c> schema. A provider binds
        /// <see cref="IPhotoMemoriesFeature"/> on accounts with Photos read access; memories sync at most once a day per
        /// account and show on Today through private image handles.
        /// </summary>
        public ITayOsBuilder AddPhotos()
        {
            tayOs.AddAccountAccessArea(new(PhotosAccountAccess.ReadId, "Read photos",
                    "See memories, albums and recent photos without changing them."))
                .AddDbModelPlugin<PhotosModel>()
                .AddJob<DashboardJobPayload, PhotoMemorySync>(PhotosJobKinds.SyncMemories, replaySafe: true,
                    coalescing: JobCoalescing.SameKindAndConnection, connection: JobConnection.Required,
                    createPayload: _ => new("Photos", "Sync memories", null), recordCopilotSessions: false)
                .AddAccountSync<IPhotoMemoriesFeature>(PhotosJobKinds.SyncMemories, SyncInterval, "Photos", "Scheduled memories sync")
                .AddTodayCardContributor<PhotosOnThisDayCard>()
                .AddFeatureProvider<IUserFeatureContext, PhotosUserLink>();
            var services = tayOs.Builder.Services;
            services.TryAddSingleton<Func<ITayOsUser, IPhotoMemoryStore>>(provider =>
                user => ActivatorUtilities.CreateInstance<PhotoMemoryStore>(provider, user));
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobAdmissionPolicy, PhotoMemorySyncAdmission>());
            return tayOs;
        }
    }
}
