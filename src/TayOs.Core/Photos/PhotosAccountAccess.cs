using TayOs.Accounts;

namespace TayOs.Photos;

public static class PhotosAccountAccess
{
    public const string ReadId = "photos.read";
    public static readonly ConnectedAccountAccess Read = new(ReadId);
}

/// <summary>The Photos read grant maps to this feature. No provider binds it yet.</summary>
public interface IPhotosReadFeature;
