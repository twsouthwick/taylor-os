using TayOs.Feeds;

namespace TayOs.Components.Panes.News;

public sealed class NewsSourcesSection : SettingsSectionView<NewsSourcesSettingsTab>
{
    internal const string SectionId = "news";
    internal const string Href = "./" + SettingsPaneView.PaneId + "/" + SectionId;

    public override string Id => SectionId;
    public override string Title => "News sources";
    public override string Icon => "▤";
    public override UserFeatureRequirement ConfiguredWhen { get; } =
        UserFeatureRequirement.Any<IFeedSource>(NewsPaneView.RefreshFeedsAsync);

    public override IEnumerable<PaneControl> SetupActions
    {
        get
        {
            yield return new PaneButtonControl("follow-feed", PaneRegion.Main,
                new("Follow a feed", default) { Href = Href, SameTab = true });
        }
    }
}
