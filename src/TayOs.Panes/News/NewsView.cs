namespace TayOs.Components.Panes.News;

public enum NewsViewKind
{
    Stories,
    Subscriptions,
    Publishers,
    GroupedDigest,
}

/// <summary>The News rail selection, optionally scoped to stories from one feed.</summary>
public readonly record struct NewsView(NewsViewKind Kind, Guid? Feed = null)
{
    public static NewsView AllStories { get; } = new(NewsViewKind.Stories);
}
