using TayOs.Plugins;

namespace TayOs.Photos;

public static class PhotosModule
{
    extension(ITayOsBuilder tayOs)
    {
        public ITayOsBuilder AddPhotos() =>
            tayOs.AddAccountAccessArea(new(PhotosAccountAccess.ReadId, "Read photos",
                "See memories, albums and recent photos without changing them."));
    }
}
