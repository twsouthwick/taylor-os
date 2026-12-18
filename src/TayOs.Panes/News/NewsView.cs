namespace TayOs.Components.Panes.News;

public enum NewsViewKind
{
    Stories,
    Subscriptions,
    Publishers,
}

/// <summary>The News rail selection: stories (optionally from one feed), subscriptions or publishers.</summary>
public readonly record struct NewsView(NewsViewKind Kind, Guid? Feed = null)
{
    public static NewsView AllStories { get; } = new(NewsViewKind.Stories);
}
