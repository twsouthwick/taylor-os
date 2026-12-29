using TayOs.Pages;

namespace TayOs.Components.Panes.Today;

internal static class TodayBlockInfo
{
    public const string NowNext = "today-now-next";
    public const string NeedsYou = "today-needs-you";
    public const string Agenda = "today-agenda";
    public const string Recommendations = "today-recommendations";
    public const string Jobs = "today-job-attention";
    public const string Sources = "today-sources";
    public const string Edition = "today-paper-edition";

    public static IReadOnlyList<PageBlockInfo> All { get; } =
    [
        new(NowNext, "Now / Next"),
        new(NeedsYou, "Needs you"),
        new(Agenda, "Agenda"),
        new(Recommendations, "Recommended actions"),
        new(Jobs, "Jobs need attention"),
        new(Sources, "Sources"),
        new(Edition, "The Today Paper"),
    ];
}
