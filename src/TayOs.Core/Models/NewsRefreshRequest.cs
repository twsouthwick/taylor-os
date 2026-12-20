namespace TayOs.Models;

public static class NewsRefreshRequest
{
    public const string Source = "news";
    public const string Title = "Refresh news feeds";
}

/// <summary>The well-known News job kinds. Their names are stored, so they never change.</summary>
public static class NewsJobKinds
{
    public static JobKind RefreshNews { get; } = new("RefreshNews");
    public static JobKind DigestNews { get; } = new("DigestNews");
}
