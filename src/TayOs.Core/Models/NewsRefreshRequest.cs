namespace TayOs.Models;

public static class NewsRefreshRequest
{
    public const string Source = "news";
    public const string Title = "Refresh news feeds";
}

/// <summary>The well-known News job kinds. Their names are stored, so they never change.</summary>
public static class NewsJobKinds
{
    private static readonly JobKind RefreshNewsKind = new("RefreshNews");
    private static readonly JobKind DigestNewsKind = new("DigestNews");

    extension(JobKind)
    {
        public static JobKind RefreshNews => RefreshNewsKind;
        public static JobKind DigestNews => DigestNewsKind;
    }
}
