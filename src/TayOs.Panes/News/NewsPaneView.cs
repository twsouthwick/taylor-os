namespace TayOs.Components.Panes.News;

public sealed class NewsPaneView : ControlPaneView<NewsTab>, IPaneView
{
    public override string Id => "news";
    public override string Title => "News";
    public override string Icon => "▤";
}